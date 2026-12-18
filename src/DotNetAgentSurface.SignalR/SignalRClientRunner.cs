using System.Net;
using System.Text.Json;
using DotNetAgentSurface.Core;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

namespace DotNetAgentSurface.SignalR;

internal sealed record SignalRClientTarget(string Hub, Func<IServiceProvider, Uri> UrlFactory, SignalRClientHubOptions Options)
{
    internal Uri ResolveUrl(IServiceProvider services) =>
        SignalRClientRunner.ValidateUrl(UrlFactory(services), Options);
}

internal static class SignalRClientRunner
{
    internal static SignalRClientTarget CreateTarget(string hubName, Uri url, SignalRClientHubOptions options)
    {
        ValidateOptions(options);
        ValidateUrl(url, options);
        return new SignalRClientTarget(hubName, _ => url, options);
    }

    internal static SignalRClientTarget CreateTarget(string hubName, Func<IServiceProvider, Uri> urlFactory, SignalRClientHubOptions options)
    {
        ValidateOptions(options);
        return new SignalRClientTarget(hubName, urlFactory, options);
    }

    private static void ValidateOptions(SignalRClientHubOptions options)
    {
        if (options.Timeout <= TimeSpan.Zero)
        {
            throw new AgentSurfaceConfigurationException("The SignalR hub Timeout must be positive.");
        }
    }

    internal static Uri ValidateUrl(Uri? url, SignalRClientHubOptions options)
    {
        if (url is null || !url.IsAbsoluteUri || url.Scheme is not ("http" or "https"))
        {
            throw new AgentSurfaceConfigurationException("The SignalR hub URL must be an absolute http or https URL.");
        }

        if (!string.IsNullOrEmpty(url.UserInfo))
        {
            throw new AgentSurfaceConfigurationException("The SignalR hub URL must not embed credentials.");
        }

        if (!url.IsLoopback)
        {
            if (!options.AllowNonLoopbackEndpoint)
            {
                throw new AgentSurfaceConfigurationException("The SignalR hub URL must be a loopback address unless AllowNonLoopbackEndpoint is set.");
            }

            if (url.Scheme != "https")
            {
                throw new AgentSurfaceConfigurationException("A non-loopback SignalR hub URL must use https.");
            }
        }

        return url;
    }
    internal static async Task<SignalRClientInvocationResult<TResult>> InvokeAsync<TResult>(
        SignalRClientTarget target,
        string method,
        object?[] arguments,
        SignalRClientMethodOptions options,
        IServiceProvider services,
        OperationInvocationContext invocation,
        CancellationToken cancellationToken)
    {
        using var timeout = CreateTimeout(target, options);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var url = target.ResolveUrl(services);
        var events = new CapturedEvents(options.MaxCapturedEvents);
        Lease? lease = null;
        try
        {
            lease = await OpenAsync(target, url, options, services, invocation, events, cancellationToken, timeout, linked.Token).ConfigureAwait(false);
            var result = await lease.Connection.InvokeCoreAsync<TResult>(method, arguments, linked.Token).ConfigureAwait(false);
            await events.SettleAsync(options.CallerEvents.Count > 0, linked.Token).ConfigureAwait(false);
            var (captured, truncated) = events.Snapshot();
            return new SignalRClientInvocationResult<TResult>(target.Hub, method, result, captured, truncated);
        }
        catch (Exception exception) when (Translate(exception, target, method, cancellationToken, timeout) is { } translated)
        {
            lease?.Discard(exception);
            throw translated;
        }
        catch (Exception exception)
        {
            lease?.Discard(exception);
            throw;
        }
        finally
        {
            if (lease is not null)
            {
                await lease.ReleaseAsync().ConfigureAwait(false);
            }
        }
    }

    internal static async Task<SignalRClientStreamResult<TItem>> StreamAsync<TItem>(
        SignalRClientTarget target,
        string method,
        object?[] arguments,
        SignalRClientStreamOptions options,
        IServiceProvider services,
        OperationInvocationContext invocation,
        CancellationToken cancellationToken)
    {
        using var timeout = CreateTimeout(target, options);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var url = target.ResolveUrl(services);
        var events = new CapturedEvents(0);
        var items = new List<TItem>();
        var end = SignalRStreamEnd.Completed;
        Lease? lease = null;
        try
        {
            lease = await OpenAsync(target, url, options, services, invocation, events, cancellationToken, timeout, linked.Token).ConfigureAwait(false);
            try
            {
                await foreach (var item in lease.Connection.StreamAsyncCore<TItem>(method, arguments, linked.Token).ConfigureAwait(false))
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
                lease.Discard(null);
            }

            return new SignalRClientStreamResult<TItem>(target.Hub, method, items, end);
        }
        catch (Exception exception) when (Translate(exception, target, method, cancellationToken, timeout) is { } translated)
        {
            lease?.Discard(exception);
            throw translated;
        }
        catch (Exception exception)
        {
            lease?.Discard(exception);
            throw;
        }
        finally
        {
            if (lease is not null)
            {
                await lease.ReleaseAsync().ConfigureAwait(false);
            }
        }
    }

    private static CancellationTokenSource CreateTimeout(SignalRClientTarget target, SignalRClientMethodOptions options) =>
        new(options.Timeout ?? target.Options.Timeout);

    private static async Task<Lease> OpenAsync(
        SignalRClientTarget target,
        Uri url,
        SignalRClientMethodOptions options,
        IServiceProvider services,
        OperationInvocationContext invocation,
        CapturedEvents events,
        CancellationToken caller,
        CancellationTokenSource timeout,
        CancellationToken token)
    {
        if (invocation.Session is { } session && CanShareConnection(target.Options, invocation))
        {
            var connections = session.GetOrAdd(typeof(SessionConnections), static () => new SessionConnections());
            return await connections.LeaseAsync(
                target.Options,
                url,
                invocation.Credential,
                connection => AttachHandlers(connection, options, events),
                () => ConnectAsync(target, url, options, services, events, shared: true, caller, timeout, token),
                token).ConfigureAwait(false);
        }

        var (single, handlers) = await ConnectAsync(target, url, options, services, events, shared: false, caller, timeout, token).ConfigureAwait(false);
        return new Lease(single, handlers, null);
    }

    private static bool CanShareConnection(SignalRClientHubOptions options, OperationInvocationContext invocation)
    {
        if (!options.ReuseConnectionInSession)
        {
            return false;
        }

        return string.IsNullOrEmpty(invocation.Credential) || options.KeepCredentialedConnection;
    }

    private static async Task<(HubConnection Connection, List<IDisposable> Handlers)> ConnectAsync(
        SignalRClientTarget target,
        Uri url,
        SignalRClientMethodOptions options,
        IServiceProvider services,
        CapturedEvents events,
        bool shared,
        CancellationToken caller,
        CancellationTokenSource timeout,
        CancellationToken token)
    {
        var connection = Build(target, url, services, shared);
        var handlers = AttachHandlers(connection, options, events);
        try
        {
            await StartAsync(connection, target, caller, timeout, token).ConfigureAwait(false);
            return (connection, handlers);
        }
        catch
        {
            await CloseAsync(connection).ConfigureAwait(false);
            throw;
        }
    }
    private static HubConnection Build(SignalRClientTarget target, Uri url, IServiceProvider services, bool shared) =>
        new HubConnectionBuilder()
            .WithUrl(url, connectionOptions =>
            {
                connectionOptions.HttpMessageHandlerFactory = inner =>
                {
                    if (inner is HttpClientHandler handler)
                    {
                        handler.AllowAutoRedirect = false;
                    }

                    return new SameOriginHandler(inner, url);
                };
                if (shared)
                {
                    // Long polling asks the access token provider again on every poll, after the call's scope and credential are gone.
                    connectionOptions.Transports = HttpTransportType.WebSockets | HttpTransportType.ServerSentEvents;
                }

                target.Options.ConfigureConnection?.Invoke(connectionOptions, services);
                if (shared)
                {
                    connectionOptions.AccessTokenProvider = SessionSafe(connectionOptions.AccessTokenProvider);
                }
            })
            .Build();

    // The provider may use services of the opening call's scope, which is disposed while the shared connection lives on; the 401 retry of
    // the HTTP handler then asks again, so fall back to the last token it returned instead of touching a disposed scope.
    private static Func<Task<string?>>? SessionSafe(Func<Task<string?>>? provider)
    {
        if (provider is null)
        {
            return null;
        }

        string? last = null;
        return async () =>
        {
            try
            {
                last = await provider().ConfigureAwait(false);
            }
            catch (ObjectDisposedException) when (last is not null)
            {
                // Scope of the opening call is gone; reuse the last token it returned.
            }

            return last;
        };
    }
    private static List<IDisposable> AttachHandlers(HubConnection connection, SignalRClientMethodOptions options, CapturedEvents events)
    {
        var handlers = new List<IDisposable>();
        foreach (var (name, argumentCount, project) in options.CallerEvents)
        {
            var types = Enumerable.Repeat(typeof(JsonElement), argumentCount).ToArray();
            handlers.Add(connection.On(name, types, arguments =>
            {
                events.Arrived();
                try
                {
                    var raw = arguments.Cast<JsonElement>().ToArray();
                    if (project is null)
                    {
                        events.Add(name, raw);
                    }
                    else if (project(raw) is { } projected)
                    {
                        events.Add(name, projected);
                    }
                }
                catch (Exception exception) when (exception is JsonException or InvalidCastException or ArgumentException or NotSupportedException or InvalidOperationException)
                {
                    // A payload that does not fit the projection must not fail the call.
                }
                finally
                {
                    events.Completed();
                }

                return Task.CompletedTask;
            }));
        }

        return handlers;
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

        return new OperationException($"Could not connect to SignalR hub '{target.Hub}': {Categorize(exception)}.", exception);
    }

    private static string Categorize(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case System.Security.Authentication.AuthenticationException:
                    return "TLS handshake failed";
                case System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.ConnectionRefused }:
                    return "connection refused";
                case System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.HostNotFound or System.Net.Sockets.SocketError.NoData or System.Net.Sockets.SocketError.TryAgain }:
                    return "host name could not be resolved";
                case System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.TimedOut }:
                    return "connection timed out";
            }
        }

        return "connection failed";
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

    internal static async Task CloseAsync(HubConnection connection)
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
        private int _inFlight;

        // Counted when an event arrives, before its projection runs, so settling cannot return while one is still being projected.
        public void Arrived()
        {
            Interlocked.Increment(ref _seen);
            Interlocked.Increment(ref _inFlight);
        }

        public void Completed() => Interlocked.Decrement(ref _inFlight);

        public void Add(string name, JsonElement[] arguments)
        {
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
                if (current == last && Volatile.Read(ref _inFlight) == 0)
                {
                    return;
                }

                last = current;
            }

            // The settle window passed with a projection still running: give it the rest of the call's own budget.
            while (Volatile.Read(ref _inFlight) > 0)
            {
                await Task.Delay(10, cancellationToken).ConfigureAwait(false);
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






