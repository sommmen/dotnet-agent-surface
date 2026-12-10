using System.Collections.Concurrent;
using DotNetCore.CAP.Messages;
using DotNetCore.CAP.Persistence;
using Microsoft.Extensions.Options;

namespace DotNetAgentSurface.Cap;

internal sealed class CapPublishOutcomeTracker(IOptions<CapPublisherRuntimeOptions> options, int maxRetainedEntries) : ICapPublishOutcomeTracker
{
    private const int DefaultMaxRetainedEntries = 1000;
    internal const string UnconfirmedError = "stored, not confirmed sent";
    internal const string UncommittedError = "stored, not sent: the transaction was not committed";

    private static readonly AsyncLocal<CapPublishScope?> CurrentScope = new();

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _order = new();
    private readonly Lock _trimLock = new();
    private readonly CapPublisherRuntimeOptions _options = options.Value;

    public CapPublishOutcomeTracker(IOptions<CapPublisherRuntimeOptions> options)
        : this(options, DefaultMaxRetainedEntries)
    {
    }

    private readonly Lock _probeLock = new();
    private bool _probed;
    private string? _probeFailure;

    public bool IsEnabled => _options.Enabled && ProbeFailure is null;

    public string? DisabledReason => !_options.Enabled ? _options.DisabledReason : ProbeFailure is { } failure ? _options.DisabledReason ?? failure : null;

    // Probed once, on first use, so a process pays the connect at most once and only when it publishes.
    // The probe blocks the first caller (and callers waiting on the lock) for at most ProbeTimeout; IsEnabled is synchronous by contract.
    private string? ProbeFailure
    {
        get
        {
            if (Volatile.Read(ref _probed))
            {
                return _probeFailure;
            }

            lock (_probeLock)
            {
                if (!_probed)
                {
                    _probeFailure = Probe(_options);
                    Volatile.Write(ref _probed, true);
                }

                return _probeFailure;
            }
        }
    }

    private static string? Probe(CapPublisherRuntimeOptions options)
    {
        if (options is not { Enabled: true } || (options.ProbeEndpoint is null && options.ProbeAsync is null))
        {
            return null;
        }

        var timeout = NormalizeTimeout(options.ProbeTimeout);
        using var cancellation = timeout == Timeout.InfiniteTimeSpan ? new CancellationTokenSource() : new CancellationTokenSource(timeout);
        var description = options.ProbeEndpoint is { } described ? $"the broker at {described}" : "the broker";
        try
        {
            if (options.ProbeEndpoint is { } endpoint)
            {
                using var socket = endpoint is System.Net.DnsEndPoint
                    ? new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp)
                    : new System.Net.Sockets.Socket(endpoint.AddressFamily, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
                socket.ConnectAsync(endpoint, cancellation.Token).AsTask().GetAwaiter().GetResult();
            }
        }
        catch (OperationCanceledException)
        {
            return $"{description} did not accept a connection within {timeout.TotalSeconds:0.###}s";
        }
        catch (Exception exception)
        {
            return $"{description} is unreachable: {FirstLine(exception.GetBaseException().Message) ?? exception.GetType().Name}";
        }

        if (options.ProbeAsync is not { } deeper)
        {
            return null;
        }

        try
        {
            // WaitAsync bounds the wait even when the probe ignores its token; an abandoned probe keeps running but never blocks publishing.
            return FirstLine(Task.Run(() => deeper(cancellation.Token)).WaitAsync(cancellation.Token).GetAwaiter().GetResult());
        }
        catch (OperationCanceledException)
        {
            return $"{description} did not answer the probe within {timeout.TotalSeconds:0.###}s";
        }
        catch (Exception exception)
        {
            return $"{description} failed the probe: {FirstLine(exception.GetBaseException().Message) ?? exception.GetType().Name}";
        }
    }
    internal TimeSpan FlushTimeout => _options.FlushTimeout;

    internal static CapPublishScope? Scope
    {
        get => CurrentScope.Value;
        set => CurrentScope.Value = value;
    }

    public CapPublishEvents Snapshot() =>
        Group(_order.Distinct().Select(id => _entries.TryGetValue(id, out var entry) ? entry : null).OfType<Entry>());

    public async Task<CapPublishedEvent?> WaitForOutcomeAsync(string messageId, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (!_entries.TryGetValue(messageId, out var entry))
        {
            return null;
        }

        try
        {
            await entry.Outcome.Task.WaitAsync(NormalizeTimeout(timeout), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }

        return entry.ToEvent();
    }

    public async Task<CapPublishEvents> FlushAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        await WaitForInFlightAsync(_entries.Values, timeout, cancellationToken).ConfigureAwait(false);
        return Snapshot();
    }

    internal async Task<CapPublishEvents?> FlushScopeAsync(CapPublishScope scope, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var entries = scope.Entries;
        if (entries.Count == 0)
        {
            return null;
        }

        var release = true;
        try
        {
            await WaitForInFlightAsync(entries, timeout, cancellationToken).ConfigureAwait(false);
            return Group(entries);
        }
        catch (OperationCanceledException)
        {
            release = false;
            throw;
        }
        finally
        {
            if (release)
            {
                Release(scope, entries);
            }
        }
    }

    internal void RecordStored(string messageId, string? topic)
    {
        Touch(messageId, topic);
    }

    internal void RecordEnqueued(MediumMessage message)
    {
        var entry = Touch(message.Origin.GetId(), message.Origin.GetName());
        lock (entry)
        {
            entry.IsInFlight = true;
        }
    }

    internal void RecordScheduled(MediumMessage message, DateTime publishTime)
    {
        var entry = Touch(message.Origin.GetId(), message.Origin.GetName());
        lock (entry)
        {
            entry.DelayedUntil = new DateTimeOffset(publishTime.ToUniversalTime(), TimeSpan.Zero);
        }

        Resolve(entry, CapPublishStatus.Scheduled, null);
    }

    internal void RecordSkipped(MediumMessage message, string? reason) =>
        RecordSkipped(message.Origin.GetId(), message.Origin.GetName(), reason);

    internal void RecordSkipped(string messageId, string? topic, string? reason) =>
        Resolve(Touch(messageId, topic), CapPublishStatus.Skipped, reason);

    internal void RecordSent(MediumMessage message) =>
        Resolve(Touch(message.Origin.GetId(), message.Origin.GetName()), CapPublishStatus.Sent, null);

    internal void RecordFailed(MediumMessage message, Exception? exception) =>
        Resolve(Touch(message.Origin.GetId(), message.Origin.GetName()), CapPublishStatus.Failed, FirstLine(exception?.GetBaseException().Message) ?? "The send failed.");

    internal static string? FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var end = text.IndexOfAny(['\r', '\n']);
        return (end < 0 ? text : text[..end]).Trim();
    }

    internal static TimeSpan NormalizeTimeout(TimeSpan timeout) =>
        timeout == Timeout.InfiniteTimeSpan || timeout >= TimeSpan.Zero ? timeout : TimeSpan.Zero;

    private static async Task WaitForInFlightAsync(IEnumerable<Entry> entries, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var pending = entries.Where(static entry => entry.IsInFlight && !entry.Outcome.Task.IsCompleted).Select(static entry => entry.Outcome.Task).ToArray();
        if (pending.Length == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAll(pending).WaitAsync(NormalizeTimeout(timeout), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
    }

    private static CapPublishEvents Group(IEnumerable<Entry> entries)
    {
        var published = new List<CapPublishedEvent>();
        var failed = new List<CapPublishedEvent>();
        var pending = new List<CapPublishedEvent>();
        foreach (var entry in entries)
        {
            var item = entry.ToEvent();
            (item.Status switch
            {
                CapPublishStatus.Sent or CapPublishStatus.Scheduled => published,
                CapPublishStatus.Failed => failed,
                _ => pending,
            }).Add(item);
        }

        return new CapPublishEvents(published, failed, pending);
    }

    private Entry Touch(string messageId, string? topic)
    {
        var entry = _entries.GetOrAdd(messageId, static id => new Entry(id));
        var scope = Scope;
        lock (entry)
        {
            if (!string.IsNullOrEmpty(topic))
            {
                entry.Topic = topic;
            }

            if (!entry.IsListed)
            {
                entry.IsListed = true;
                _order.Enqueue(messageId);
                Trim();
            }

            if (scope is not null && entry.OwnerScope is null && scope.TryAdd(entry))
            {
                entry.OwnerScope = scope;
            }
        }

        return entry;
    }

    private void Trim()
    {
        lock (_trimLock)
        {
            while (_order.Count > maxRetainedEntries && _order.TryDequeue(out var oldest))
            {
                // An evicted entry that is still unresolved (rolled back, hung, never dispatched) reports
                // Stored so its waiters return instead of hanging on an outcome nobody will set.
                if (!_entries.TryGetValue(oldest, out var entry))
                {
                    continue;
                }

                // An entry of a running operation stays until that operation has reported, so its later outcome still lands.
                if (entry.OwnerScope is { } scope && scope.TryDeferEviction(entry))
                {
                    continue;
                }

                Evict(oldest, entry);
            }
        }
    }

    private void Evict(string messageId, Entry entry)
    {
        if (_entries.TryRemove(new KeyValuePair<string, Entry>(messageId, entry)))
        {
            entry.Outcome.TrySetResult(CapPublishStatus.Stored);
        }
    }

    private void Release(CapPublishScope scope, IReadOnlyList<Entry> entries)
    {
        scope.Complete();
        foreach (var entry in entries)
        {
            lock (entry)
            {
                entry.OwnerScope = null;
            }

            if (entry.IsEvictionDeferred)
            {
                Evict(entry.MessageId, entry);
            }
        }
    }

    private static void Resolve(Entry entry, CapPublishStatus status, string? error)
    {
        lock (entry)
        {
            // The first resolution wins, matching what WaitForOutcomeAsync already returned.
            if (entry.Outcome.Task.IsCompleted)
            {
                return;
            }

            entry.Status = status;
            entry.Error = error;
            entry.Outcome.TrySetResult(status);
        }
    }

    internal sealed class Entry(string messageId)
    {
        public string MessageId { get; } = messageId;

        public string Topic { get; set; } = string.Empty;

        public CapPublishStatus? Status { get; set; }

        public string? Error { get; set; }

        public DateTimeOffset? DelayedUntil { get; set; }

        public bool IsInFlight { get; set; }

        public bool IsListed { get; set; }

        public volatile bool IsEvictionDeferred;

        public CapPublishScope? OwnerScope { get; set; }

        public TaskCompletionSource<CapPublishStatus> Outcome { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CapPublishedEvent ToEvent()
        {
            lock (this)
            {
                return Status is { } status
                    ? new CapPublishedEvent(MessageId, Topic, status, Error, DelayedUntil)
                    : new CapPublishedEvent(MessageId, Topic, CapPublishStatus.Stored, IsInFlight ? UnconfirmedError : UncommittedError);
            }
        }
    }
}

internal sealed class CapPublishScope(CapPublishScope? parent)
{
    private readonly List<CapPublishOutcomeTracker.Entry> _entries = [];
    private bool _completed;

    public CapPublishScope? Parent { get; } = parent;

    public IReadOnlyList<CapPublishOutcomeTracker.Entry> Entries
    {
        get
        {
            lock (_entries)
            {
                return _entries.ToArray();
            }
        }
    }

    public bool TryAdd(CapPublishOutcomeTracker.Entry entry)
    {
        lock (_entries)
        {
            if (_completed)
            {
                return false;
            }

            _entries.Add(entry);
            return true;
        }
    }

    public bool TryDeferEviction(CapPublishOutcomeTracker.Entry entry)
    {
        lock (_entries)
        {
            if (_completed)
            {
                return false;
            }

            entry.IsEvictionDeferred = true;
            return true;
        }
    }

    public void Complete()
    {
        lock (_entries)
        {
            _completed = true;
            _entries.Clear();
        }
    }
}


