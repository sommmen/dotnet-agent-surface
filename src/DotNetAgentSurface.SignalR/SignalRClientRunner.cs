using System.Net;
using System.Text.Json;
using DotNetAgentSurface.Core;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

namespace DotNetAgentSurface.SignalR;

internal sealed record SignalRClientTarget(string Hub, Uri Url, SignalRClientHubOptions Options);

internal static class SignalRClientRunner
{
    internal static SignalRClientTarget CreateTarget(string hubName, Uri url, SignalRClientHubOptions options)
    {
        if (!url.IsAbsoluteUri || url.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException("The SignalR hub URL must be an absolute http or https URL.", nameof(url));
        }

        if (!string.IsNullOrEmpty(url.UserInfo))
        {
            throw new ArgumentException("The SignalR hub URL must not embed credentials.", nameof(url));
        }

        if (!url.IsLoopback)
        {
            if (!options.AllowNonLoopbackEndpoint)
            {
                throw new ArgumentException("The SignalR hub URL must be a loopback address unless AllowNonLoopbackEndpoint is set.", nameof(url));
            }

            if (url.Scheme != "https")
            {
                throw new ArgumentException("A non-loopback SignalR hub URL must use https.", nameof(url));
            }
        }

        if (options.Timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "The hub Timeout must be positive.");
        }

        return new SignalRClientTarget(hubName, url, options);
    }

    internal static async Task<SignalRClientInvocationResult<TResult>> InvokeAsync<TResult>(
        SignalRClientTarget target,
        string method,
        object?[] arguments,
        SignalRClientMethodOptions options,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        using var timeout = CreateTimeout(target, options);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var events = new CapturedEvents(options.MaxCapturedEvents);
        var connection = Build(target, options, services, events);
        try
        {
            await StartAsync(connection, target, cancellationToken, timeout, linked.Token).ConfigureAwait(false);
            var result = await connection.InvokeCoreAsync<TResult>(method, arguments, linked.Token).ConfigureAwait(false);
            await events.SettleAsync(options.CallerEvents.Count > 0, linked.Token).ConfigureAwait(false);
            var (captured, truncated) = events.Snapshot();
            return new SignalRClientInvocationResult<TResult>(target.Hub, method, result, captured, truncated);
        }
        catch (Exception exception) when (Translate(exception, target, method, cancellationToken, timeout) is { } translated)
        {
            throw translated;
        }
        finally
        {
            await CloseAsync(connection).ConfigureAwait(false);
        }
    }

    internal static async Task<SignalRClientStreamResult<TItem>> StreamAsync<TItem>(
        SignalRClientTarget target,
        string method,
        object?[] arguments,
        SignalRClientStreamOptions options,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        using var timeout = CreateTimeout(target, options);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var events = new CapturedEvents(0);
        var connection = Build(target, options, services, events);
        var items = new List<TItem>();
        var end = SignalRStreamEnd.Completed;
        try
        {
            await StartAsync(connection, target, cancellationToken, timeout, linked.Token).ConfigureAwait(false);
            try
            {
                await foreach (var item in connection.StreamAsyncCore<TItem>(method, arguments, linked.Token).ConfigureAwait(false))
                {
                    items.Add(item);
                    if (items.Count >= options.MaxItems)
                    {
                        end = SignalRStreamEnd.ItemLimit;
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                end = SignalRStreamEnd.TimeLimit;
            }

            return new SignalRClientStreamResult<TItem>(target.Hub, method, items, end);
        }
        catch (Exception exception) when (Translate(exception, target, method, cancellationToken, timeout) is { } translated)
        {
            throw translated;
        }
        finally
        {
            await CloseAsync(connection).ConfigureAwait(false);
        }
    }

    private static CancellationTokenSource CreateTimeout(SignalRClientTarget target, SignalRClientMethodOptions options) =>
        new(options.Timeout ?? target.Options.Timeout);

    private static HubConnection Build(SignalRClientTarget target, SignalRClientMethodOptions options, IServiceProvider services, CapturedEvents events)
    {
        var connection = new HubConnectionBuilder()
            .WithUrl(target.Url, connectionOptions =>
            {
                connectionOptions.HttpMessageHandlerFactory = inner =>
                {
                    if (inner is HttpClientHandler handler)
                    {
                        handler.AllowAutoRedirect = false;
                    }

                    return new SameOriginHandler(inner, target.Url);
                };
                target.Options.ConfigureConnection?.Invoke(connectionOptions, services);
            })
            .Build();

        foreach (var (name, argumentCount) in options.CallerEvents)
        {
            var types = Enumerable.Repeat(typeof(JsonElement), argumentCount).ToArray();
            connection.On(name, types, arguments =>
            {
                events.Add(name, arguments.Cast<JsonElement>().ToArray());
                return Task.CompletedTask;
            });
        }

        return connection;
    }

    private static async Task StartAsync(HubConnection connection, SignalRClientTarget target, CancellationToken caller, CancellationTokenSource timeout, CancellationToken token)
    {
        try
        {
            await connection.StartAsync(token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !caller.IsCancellationRequested)
        {
            if (timeout.IsCancellationRequested)
            {
                throw new OperationException($"Connecting to SignalR hub '{target.Hub}' timed out.");
            }

            throw ToConnectFailure(exception, target);
        }
    }

    private static OperationException ToConnectFailure(Exception exception, SignalRClientTarget target)
    {
        if (exception is HttpRequestException { StatusCode: { } status })
        {
            var reason = status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                ? "rejected the credentials or the caller is not authorized"
                : $"answered HTTP {(int)status}";
            return new OperationException($"SignalR hub '{target.Hub}' {reason}.", exception);
        }

        return new OperationException($"Could not connect to SignalR hub '{target.Hub}'.", exception);
    }

    private static Exception? Translate(Exception exception, SignalRClientTarget target, string method, CancellationToken caller, CancellationTokenSource timeout)
    {
        switch (exception)
        {
            case OperationException:
                return null;
            case OperationCanceledException when caller.IsCancellationRequested:
                return null;
            case OperationCanceledException when timeout.IsCancellationRequested:
                return new OperationException($"SignalR hub '{target.Hub}' method '{method}' did not finish within the time limit.");
            case HubException hub:
                return new OperationException($"SignalR hub '{target.Hub}' method '{method}' failed: {hub.Message}", exception);
            default:
                return new OperationException($"SignalR hub '{target.Hub}' method '{method}' failed because the connection broke.", exception);
        }
    }

    private static async Task CloseAsync(HubConnection connection)
    {
        try
        {
            using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await connection.StopAsync(stopTimeout.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
        finally
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class CapturedEvents(int limit)
    {
        private readonly List<SignalRCallerEvent> _events = [];
        private readonly Lock _gate = new();
        private bool _truncated;
        private int _seen;

        public void Add(string name, JsonElement[] arguments)
        {
            Interlocked.Increment(ref _seen);
            lock (_gate)
            {
                if (_events.Count >= limit)
                {
                    _truncated = true;
                    return;
                }

                _events.Add(new SignalRCallerEvent(name, arguments));
            }
        }

        public async Task SettleAsync(bool expectEvents, CancellationToken cancellationToken)
        {
            // The client dispatches server invocations on its own queue, so a completion can overtake events sent before it.
            if (!expectEvents)
            {
                return;
            }

            var settleUntil = DateTime.UtcNow + TimeSpan.FromMilliseconds(500);
            var last = -1;
            while (DateTime.UtcNow < settleUntil)
            {
                await Task.Delay(30, cancellationToken).ConfigureAwait(false);
                var current = Volatile.Read(ref _seen);
                if (current == last)
                {
                    return;
                }

                last = current;
            }
        }

        public (IReadOnlyList<SignalRCallerEvent> Events, bool Truncated) Snapshot()
        {
            lock (_gate)
            {
                return (_events.ToArray(), _truncated);
            }
        }
    }

    private sealed class SameOriginHandler(HttpMessageHandler inner, Uri origin) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is not { } uri
                || !string.Equals(uri.Scheme, origin.Scheme, StringComparison.Ordinal)
                || !string.Equals(uri.Host, origin.Host, StringComparison.OrdinalIgnoreCase)
                || uri.Port != origin.Port)
            {
                throw new OperationException("The SignalR hub tried to redirect the connection to a different origin; this is not allowed.");
            }

            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                response.Dispose();
                throw new OperationException("The SignalR hub answered with an HTTP redirect; this is not allowed.");
            }

            return response;
        }
    }
}


