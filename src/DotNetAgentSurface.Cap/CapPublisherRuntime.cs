using System.Globalization;
using DotNetAgentSurface.Core;
using DotNetCore.CAP;
using DotNetCore.CAP.Internal;
using DotNetCore.CAP.Messages;
using DotNetCore.CAP.Persistence;
using DotNetCore.CAP.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DotNetAgentSurface.Cap;

internal sealed class PublisherOnlyDispatcher(IDispatcher inner, CapPublishOutcomeTracker tracker, IDataStorage storage) : IDispatcher, IAsyncDisposable
{
    private readonly CancellationTokenSource _stopping = new();
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private CancellationTokenSource? _linked;
    private volatile bool _started;
    private int _disposed;

    public async ValueTask StartAsync(CancellationToken stoppingToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _startLock.WaitAsync(stoppingToken).ConfigureAwait(false);
        try
        {
            if (_started)
            {
                return;
            }

            // The dispatcher's background loops capture this execution context; keep the operation's scope out of it.
            CapPublishOutcomeTracker.Scope = null;
            var linked = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token, stoppingToken);
            try
            {
                await inner.StartAsync(linked.Token).ConfigureAwait(false);
            }
            catch
            {
                linked.Dispose();
                throw;
            }

            _linked = linked;
            _started = true;
        }
        finally
        {
            try
            {
                _startLock.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public async ValueTask EnqueueToPublish(MediumMessage message)
    {
        if (!tracker.IsEnabled)
        {
            tracker.RecordSkipped(message, tracker.DisabledReason);
            return;
        }

        await EnsureStartedAsync().ConfigureAwait(false);
        tracker.RecordEnqueued(message);

        // The default dispatcher sends inline and its transport call takes no token, so the publisher must not await
        // it: a hung broker would otherwise hang the caller. Task.Run also keeps a transport that blocks before returning its task off this thread.
        _ = Task.Run(() => ObserveAsync(message));
    }

    public async Task EnqueueToScheduler(MediumMessage message, DateTime publishTime, object? transaction = null)
    {
        if (!tracker.IsEnabled)
        {
            message.ExpiresAt = publishTime;
            await storage.ChangePublishStateAsync(message, StatusName.Delayed, transaction).ConfigureAwait(false);
            tracker.RecordSkipped(message, tracker.DisabledReason);
            return;
        }

        await EnsureStartedAsync().ConfigureAwait(false);
        await inner.EnqueueToScheduler(message, publishTime, transaction).ConfigureAwait(false);
        tracker.RecordScheduled(message, publishTime);
    }

    public ValueTask EnqueueToExecute(MediumMessage message, ConsumerExecutorDescriptor? descriptor = null) =>
        inner.EnqueueToExecute(message, descriptor);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await tracker.FlushAsync(tracker.FlushTimeout).ConfigureAwait(false);
        }
        finally
        {
            await WaitForStopAsync(Stop(), tracker.FlushTimeout).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            var flushTimeout = CapPublishOutcomeTracker.NormalizeTimeout(tracker.FlushTimeout);
            var waitMilliseconds = flushTimeout == Timeout.InfiniteTimeSpan
                ? Timeout.Infinite
                : (int)Math.Min((flushTimeout + TimeSpan.FromSeconds(1)).TotalMilliseconds, int.MaxValue);
            tracker.FlushAsync(flushTimeout).Wait(waitMilliseconds);
        }
        catch (AggregateException)
        {
        }
        finally
        {
            try
            {
                Stop().Wait(ToWaitMilliseconds(CapPublishOutcomeTracker.NormalizeTimeout(tracker.FlushTimeout)));
            }
            catch (AggregateException)
            {
            }
        }
    }

    private static int ToWaitMilliseconds(TimeSpan timeout) =>
        timeout == Timeout.InfiniteTimeSpan ? Timeout.Infinite : (int)Math.Min((timeout + TimeSpan.FromSeconds(1)).TotalMilliseconds, int.MaxValue);

    // Cancel() runs CAP's cancellation callbacks inline and one of them blocks on the database, so it runs off-thread
    // and the dependencies it uses are released only once it has finished.
    private Task Stop()
    {
        var cancel = Task.Run(_stopping.Cancel);
        _ = cancel.ContinueWith(
            static (_, state) => ((PublisherOnlyDispatcher)state!).Cleanup(),
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return cancel;
    }

    private void Cleanup()
    {
        try
        {
            inner.Dispose();
        }
        catch (Exception)
        {
        }

        _linked?.Dispose();
        _stopping.Dispose();
        _startLock.Dispose();
    }

    private static async Task WaitForStopAsync(Task stop, TimeSpan timeout)
    {
        try
        {
            await stop.WaitAsync(CapPublishOutcomeTracker.NormalizeTimeout(timeout)).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private async ValueTask EnsureStartedAsync()
    {
        if (!_started)
        {
            await StartAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task ObserveAsync(MediumMessage message)
    {
        try
        {
            await inner.EnqueueToPublish(message).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            tracker.RecordFailed(message, exception);
        }
    }
}

internal sealed class TrackingMessageSender(IMessageSender inner, CapPublishOutcomeTracker tracker) : IMessageSender
{
    public async Task<OperateResult> SendAsync(MediumMessage message)
    {
        OperateResult result;
        try
        {
            result = await inner.SendAsync(message).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            tracker.RecordFailed(message, exception);
            throw;
        }

        if (result.Succeeded)
        {
            tracker.RecordSent(message);
        }
        else
        {
            tracker.RecordFailed(message, result.Exception);
        }

        return result;
    }
}

internal sealed class TrackingCapPublisher(ICapPublisher inner, CapPublishOutcomeTracker tracker) : ICapPublisher
{
    public IServiceProvider ServiceProvider => inner.ServiceProvider;

    public ICapTransaction? Transaction
    {
        get => inner.Transaction;
        set => inner.Transaction = value;
    }

    public Task PublishAsync<T>(string name, T? contentObj, string? callbackName = null, CancellationToken cancellationToken = default) =>
        PublishAsync(name, contentObj, CallbackHeaders(callbackName), cancellationToken);

    public async Task PublishAsync<T>(string name, T? contentObj, IDictionary<string, string?> headers, CancellationToken cancellationToken = default)
    {
        if (SkipWhenDisabled(name, headers))
        {
            return;
        }

        await inner.PublishAsync(name, contentObj, headers, cancellationToken).ConfigureAwait(false);
        RecordStored(headers);
    }

    public Task PublishDelayAsync<T>(TimeSpan delayTime, string name, T? contentObj, string? callbackName = null, CancellationToken cancellationToken = default) =>
        PublishDelayAsync(delayTime, name, contentObj, CallbackHeaders(callbackName), cancellationToken);

    public async Task PublishDelayAsync<T>(TimeSpan delayTime, string name, T? contentObj, IDictionary<string, string?> headers, CancellationToken cancellationToken = default)
    {
        if (SkipWhenDisabled(name, headers))
        {
            return;
        }

        await inner.PublishDelayAsync(delayTime, name, contentObj, headers, cancellationToken).ConfigureAwait(false);
        RecordStored(headers);
    }

    public void Publish<T>(string name, T? contentObj, string? callbackName = null) =>
        PublishAsync(name, contentObj, callbackName).ConfigureAwait(false).GetAwaiter().GetResult();

    public void Publish<T>(string name, T? contentObj, IDictionary<string, string?> headers) =>
        PublishAsync(name, contentObj, headers).ConfigureAwait(false).GetAwaiter().GetResult();

    public void PublishDelay<T>(TimeSpan delayTime, string name, T? contentObj, IDictionary<string, string?> headers) =>
        PublishDelayAsync(delayTime, name, contentObj, headers).ConfigureAwait(false).GetAwaiter().GetResult();

    public void PublishDelay<T>(TimeSpan delayTime, string name, T? contentObj, string? callbackName = null) =>
        PublishDelayAsync(delayTime, name, contentObj, callbackName).ConfigureAwait(false).GetAwaiter().GetResult();

    private static Dictionary<string, string?> CallbackHeaders(string? callbackName) =>
        new() { [Headers.CallbackName] = callbackName };

    // CAP stores the row before it dispatches, and any started CAP instance on the same storage (a deployed retry
    // processor or scheduler) would send it later, so a disabled publisher must not reach CAP's storage at all.
    private bool SkipWhenDisabled(string name, IDictionary<string, string?> headers)
    {
        if (tracker.IsEnabled)
        {
            return false;
        }

        if (!headers.TryGetValue(Headers.MessageId, out var messageId) || string.IsNullOrEmpty(messageId))
        {
            messageId = (inner.ServiceProvider.GetService<ISnowflakeId>()?.NextId() ?? DateTime.UtcNow.Ticks).ToString(CultureInfo.InvariantCulture);
            headers[Headers.MessageId] = messageId;
        }

        var prefix = inner.ServiceProvider.GetService<IOptions<CapOptions>>()?.Value.TopicNamePrefix;
        var topic = string.IsNullOrEmpty(prefix) ? name : $"{prefix}.{name}";
        headers[Headers.MessageName] = topic;
        tracker.RecordSkipped(messageId, topic, tracker.DisabledReason);
        return true;
    }

    private void RecordStored(IDictionary<string, string?> headers)
    {
        if (headers.TryGetValue(Headers.MessageId, out var id) && !string.IsNullOrEmpty(id))
        {
            headers.TryGetValue(Headers.MessageName, out var topic);
            tracker.RecordStored(id, topic);
        }
    }
}

internal sealed class CapPublishEventsFilter(CapPublishOutcomeTracker tracker) : OperationInvocationFilter
{
    internal const string SideEffectName = "events";

    private static readonly object ScopeKey = new();

    public override ValueTask OnInvokingAsync(OperationInvocationFilterContext context)
    {
        // Not async on purpose: the AsyncLocal scope must stay set in the invoker's execution context afterwards.
        var scope = new CapPublishScope(CapPublishOutcomeTracker.Scope);
        CapPublishOutcomeTracker.Scope = scope;
        context.Items[ScopeKey] = scope;
        return default;
    }

    public override ValueTask<OperationInvocationResult> OnInvokedAsync(OperationInvocationFilterContext context, OperationInvocationResult result)
    {
        if (!context.Items.TryGetValue(ScopeKey, out var value) || value is not CapPublishScope scope)
        {
            return new(result);
        }

        CapPublishOutcomeTracker.Scope = scope.Parent;
        return AttachAsync(scope, result, context.CancellationToken);
    }

    private async ValueTask<OperationInvocationResult> AttachAsync(CapPublishScope scope, OperationInvocationResult result, CancellationToken cancellationToken)
    {
        CapPublishEvents? events;
        try
        {
            events = await tracker.FlushScopeAsync(scope, tracker.FlushTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            events = await tracker.FlushScopeAsync(scope, TimeSpan.Zero, CancellationToken.None).ConfigureAwait(false);
        }

        if (events is null)
        {
            return result;
        }

        var sideEffects = new Dictionary<string, object?>(result.SideEffects, StringComparer.Ordinal)
        {
            [SideEffectName] = events,
        };
        return result with { SideEffects = sideEffects };
    }
}
