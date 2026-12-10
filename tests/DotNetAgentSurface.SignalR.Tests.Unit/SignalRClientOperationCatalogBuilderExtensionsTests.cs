using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using DotNetAgentSurface.Core;
using DotNetAgentSurface.SignalR;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DotNetAgentSurface.SignalR.Tests.Unit;

public sealed class SignalRClientOperationCatalogBuilderExtensionsTests : IAsyncLifetime
{
    private const string ValidToken = "alice-token";
    private WebApplication _app = null!;
    private Uri _hubUrl = null!;
    private HubState _state = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSignalR();
        builder.Services.AddSingleton<HubState>();
        builder.Services.AddAuthentication("token").AddScheme<AuthenticationSchemeOptions, TokenHandler>("token", _ => { });
        builder.Services.AddAuthorization();
        _app = builder.Build();
        _app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/hubs/management") && context.Request.Headers.Authorization.Count > 0)
            {
                _state.AuthorizationHeaders.Add((string.Equals(context.Request.Headers.Upgrade, "websocket", StringComparison.OrdinalIgnoreCase), context.Request.Headers.Authorization.ToString(), context.Request.Query.ContainsKey("access_token")));
            }

            await next();
        });
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapHub<ManagementHub>("/hubs/management");
        await _app.StartAsync(TestContext.Current.CancellationToken);
        _state = _app.Services.GetRequiredService<HubState>();
        _hubUrl = new Uri(new Uri(_app.Urls.First()), "/hubs/management");
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();

    [Fact]
    public async Task Invoke_calls_the_real_hub_with_host_credentials_and_captures_caller_events()
    {
        var catalog = Catalog(ValidToken, hub => hub.Invoke<OrdersRequest, OrdersResult>("GetOrders", method =>
        {
            method.CaptureCallerEvent("Progress");
            method.SafetyLevel = AgentSafetyLevel.Safe;
        }));

        var operation = Assert.Single(catalog.Operations);
        Assert.Equal("signalr-management-get-orders", operation.Name);
        Assert.Equal(AgentSafetyLevel.Safe, operation.SafetyLevel);

        var result = await InvokeAsync(catalog, operation.Name, new() { ["request"] = Raw("{\"take\":3}") }, TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        var value = Assert.IsType<SignalRClientInvocationResult<OrdersResult>>(result.Value);
        Assert.Equal("management", value.Hub);
        Assert.Equal(new OrdersResult(3, "alice"), value.Result);
        var progress = Assert.Single(value.Events);
        Assert.Equal("Progress", progress.Name);
        Assert.Equal(3, progress.Arguments[0].GetInt32());
        Assert.False(value.EventsTruncated);
        await WaitForDisconnectsAsync(1);
        Assert.Equal(1, _state.Connected);
    }

    [Fact]
    public async Task Access_token_reaches_the_websocket_handshake_as_a_bearer_header_not_a_query_string()
    {
        var catalog = Catalog(ValidToken, hub => hub.Invoke<object>("Ping"));

        var result = await InvokeAsync(catalog, "signalr-management-ping", [], TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        Assert.Contains(_state.AuthorizationHeaders, request => request.WebSocket && request.Header == "Bearer " + ValidToken && !request.QueryToken);
    }

    [Fact]
    public async Task Invoke_without_credentials_is_rejected_by_the_hub_pipeline()
    {
        var catalog = Catalog(null, hub => hub.Invoke<OrdersRequest, OrdersResult>("GetOrders"));

        var result = await InvokeAsync(catalog, "signalr-management-get-orders", new() { ["request"] = Raw("{\"take\":1}") }, TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Contains("not authorized", result.Error);
        Assert.Equal(0, _state.Connected);
    }

    [Fact]
    public async Task Invoke_surfaces_hub_exceptions_and_event_overflow_is_flagged()
    {
        var catalog = Catalog(ValidToken, hub =>
        {
            hub.Invoke<object>("Fail");
            hub.Invoke<OrdersRequest, OrdersResult>("GetOrders", method =>
            {
                method.CaptureCallerEvent("Progress");
                method.MaxCapturedEvents = 0;
            });
        });

        var failed = await InvokeAsync(catalog, "signalr-management-fail", [], TestContext.Current.CancellationToken);
        var truncated = await InvokeAsync(catalog, "signalr-management-get-orders", new() { ["request"] = Raw("{\"take\":2}") }, TestContext.Current.CancellationToken);

        Assert.False(failed.Succeeded);
        Assert.Contains("denied on purpose", failed.Error);
        var value = Assert.IsType<SignalRClientInvocationResult<OrdersResult>>(truncated.Value);
        Assert.Empty(value.Events);
        Assert.True(value.EventsTruncated);
    }

    [Fact]
    public async Task Invoke_times_out_and_closes_the_connection()
    {
        var catalog = Catalog(ValidToken, hub => hub.Invoke<object>("Hang", method => method.Timeout = TimeSpan.FromMilliseconds(500)));

        var result = await InvokeAsync(catalog, "signalr-management-hang", [], TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Contains("time limit", result.Error);
        await WaitForDisconnectsAsync(1);
        await WaitForAsync(() => _state.HangCancelled);
    }

    [Fact]
    public async Task Invoke_honours_caller_cancellation_and_closes_the_connection()
    {
        var catalog = Catalog(ValidToken, hub => hub.Invoke<object>("Hang"));
        using var cancellation = new CancellationTokenSource();
        var pending = InvokeAsync(catalog, "signalr-management-hang", [], cancellation.Token).AsTask();
        await WaitForAsync(() => _state.HangStarted);

        await cancellation.CancelAsync();
        var result = await pending;

        Assert.True(result.IsCancelled);
        await WaitForDisconnectsAsync(1);
    }

    [Fact]
    public async Task Stream_stops_at_the_item_limit_and_at_the_time_limit()
    {
        var catalog = Catalog(ValidToken, hub =>
        {
            hub.Stream<int>("Numbers", method => method.MaxItems = 4);
            hub.Stream<int>("Slow", method =>
            {
                method.OperationName = "slow-stream";
                method.Timeout = TimeSpan.FromMilliseconds(600);
            });
        });

        var limited = await InvokeAsync(catalog, "signalr-management-numbers", [], TestContext.Current.CancellationToken);
        var timed = await InvokeAsync(catalog, "slow-stream", [], TestContext.Current.CancellationToken);

        var limitedValue = Assert.IsType<SignalRClientStreamResult<int>>(limited.Value);
        Assert.Equal(SignalRStreamEnd.ItemLimit, limitedValue.End);
        Assert.Equal([0, 1, 2, 3], limitedValue.Items);
        var timedValue = Assert.IsType<SignalRClientStreamResult<int>>(timed.Value);
        Assert.Equal(SignalRStreamEnd.TimeLimit, timedValue.End);
        Assert.Equal([0], timedValue.Items);
        await WaitForDisconnectsAsync(2);
    }

    [Fact]
    public void Only_registered_methods_become_operations_and_inputs_cannot_pick_endpoint_or_method()
    {
        var catalog = Catalog(ValidToken, hub => hub.Invoke<OrdersRequest, OrdersResult>("GetOrders"));

        var operation = Assert.Single(catalog.Operations);
        Assert.Equal(["request"], operation.Parameters.Where(parameter => !parameter.IsAmbient && !parameter.IsCancellationToken).Select(parameter => parameter.Name));
    }

    [Theory]
    [InlineData("http://example.com/hub")]
    [InlineData("https://user:secret@127.0.0.1/hub")]
    [InlineData("ftp://127.0.0.1/hub")]
    public void Unsafe_endpoints_are_rejected(string url)
    {
        Assert.Throws<AgentSurfaceConfigurationException>(() => new OperationCatalogBuilder()
            .AddSignalRClientHub("management", new Uri(url), hub => hub.Invoke<object>("Ping")));
    }

    [Fact]
    public void Non_loopback_requires_opt_in_and_https()
    {
        Assert.Throws<AgentSurfaceConfigurationException>(() => new OperationCatalogBuilder().AddSignalRClientHub(
            "management",
            new Uri("http://example.com/hub"),
            hub =>
            {
                hub.Options.AllowNonLoopbackEndpoint = true;
                hub.Invoke<object>("Ping");
            }));
        new OperationCatalogBuilder().AddSignalRClientHub(
            "management",
            new Uri("https://example.com/hub"),
            hub =>
            {
                hub.Options.AllowNonLoopbackEndpoint = true;
                hub.Invoke<object>("Ping");
            });
    }

    public sealed record DetailView(int Count);

    [Fact]
    public async Task Typed_caller_events_keep_only_the_members_of_the_type()
    {
        var catalog = Catalog(ValidToken, hub => hub.Invoke<int>("Report", method => method.CaptureCallerEvent<DetailView>("Detail")));

        var result = await InvokeAsync(catalog, "signalr-management-report", [], TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        var value = Assert.IsType<SignalRClientInvocationResult<int>>(result.Value);
        var captured = Assert.Single(value.Events);
        Assert.Equal("Detail", captured.Name);
        var json = captured.Arguments[0].GetRawText();
        Assert.Equal("{\"count\":2}", json);
        Assert.DoesNotContain("ssn-123", json);
    }

    [Fact]
    public async Task Projected_caller_events_redact_and_reshape_and_can_drop_an_event()
    {
        var catalog = Catalog(ValidToken, hub => hub.Invoke<int>("Report", method =>
        {
            method.CaptureCallerEvent("Detail", 1, arguments => arguments[0].ValueKind == System.Text.Json.JsonValueKind.Object
                ? new { Size = arguments[0].GetProperty("count").GetInt32() }
                : null);
            method.CaptureCallerEvent("Pair", 2, arguments => new { Label = arguments[0].GetString(), Number = arguments[1].GetInt32() });
        }));

        var result = await InvokeAsync(catalog, "signalr-management-report", [], TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        var value = Assert.IsType<SignalRClientInvocationResult<int>>(result.Value);
        Assert.Equal(2, value.Events.Count);
        Assert.Equal("{\"size\":2}", value.Events.Single(e => e.Name == "Detail").Arguments[0].GetRawText());
        Assert.Equal("{\"label\":\"a\",\"number\":7}", value.Events.Single(e => e.Name == "Pair").Arguments[0].GetRawText());
    }

    [Fact]
    public async Task A_slow_projection_still_finishes_before_the_call_returns()
    {
        var catalog = Catalog(ValidToken, hub => hub.Invoke<int>("Report", method => method.CaptureCallerEvent("Pair", 2, arguments =>
        {
            Thread.Sleep(900);
            return new { Label = arguments[0].GetString() };
        })));

        var result = await InvokeAsync(catalog, "signalr-management-report", [], TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        var value = Assert.IsType<SignalRClientInvocationResult<int>>(result.Value);
        Assert.Equal("{\"label\":\"a\"}", Assert.Single(value.Events).Arguments[0].GetRawText());
    }
    [Fact]
    public async Task A_throwing_projection_or_a_payload_that_does_not_fit_the_type_never_fails_the_call()
    {
        var catalog = Catalog(ValidToken, hub => hub.Invoke<int>("Report", method =>
        {
            method.CaptureCallerEvent<DetailView>("Detail");
            method.CaptureCallerEvent("Pair", 2, _ => throw new InvalidOperationException("boom"));
        }));

        var result = await InvokeAsync(catalog, "signalr-management-report", [], TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
        var value = Assert.IsType<SignalRClientInvocationResult<int>>(result.Value);
        var only = Assert.Single(value.Events);
        Assert.Equal("{\"count\":2}", only.Arguments[0].GetRawText());
    }
    [Fact]
    public void Configuration_errors_still_are_argument_exceptions()
    {
        Assert.IsAssignableFrom<ArgumentException>(Assert.Throws<AgentSurfaceConfigurationException>(() => new OperationCatalogBuilder()
            .AddSignalRClientHub("management", new Uri("http://example.com/hub"), hub => hub.Invoke<object>("Ping"))));
    }

    [Fact]
    public async Task A_url_factory_is_resolved_when_the_call_runs_and_a_bad_url_is_a_usage_error()
    {
        var resolved = 0;
        var catalog = new OperationCatalogBuilder()
            .AddSignalRClientHub("management", _ => { resolved++; return new Uri("http://example.com/hub"); }, hub => hub.Invoke<object>("Ping"))
            .Build();
        Assert.Equal(0, resolved);

        var result = await InvokeAsync(catalog, "signalr-management-ping", [], TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.True(result.IsUsageError);
        Assert.Contains("loopback", result.Error);
        Assert.Equal(1, resolved);
    }

    [Fact]
    public async Task A_url_factory_reaches_the_real_hub()
    {
        var catalog = new OperationCatalogBuilder()
            .AddSignalRClientHub("management", _ => _hubUrl, hub =>
            {
                hub.Options.ConfigureConnection = (connection, _) => connection.AccessTokenProvider = () => Task.FromResult<string?>(ValidToken);
                hub.Invoke<object>("Ping");
            })
            .Build();

        var result = await InvokeAsync(catalog, "signalr-management-ping", [], TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Error);
    }

    [Fact]
    public async Task A_refused_connection_names_the_category_and_not_the_url()
    {
        var port = System.Net.Sockets.TcpListener.Create(0);
        port.Start();
        var closed = ((System.Net.IPEndPoint)port.LocalEndpoint).Port;
        port.Stop();
        var catalog = new OperationCatalogBuilder()
            .AddSignalRClientHub("management", new Uri($"http://127.0.0.1:{closed}/hubs/management"), hub => hub.Invoke<object>("Ping"))
            .Build();

        var result = await InvokeAsync(catalog, "signalr-management-ping", [], TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Contains("connection refused", result.Error);
        Assert.DoesNotContain(closed.ToString(), result.Error);
    }

    [Fact]
    public void Hubs_need_a_valid_name_and_at_least_one_method()
    {
        var url = new Uri("http://localhost/hub");
        Assert.Throws<AgentSurfaceConfigurationException>(() => new OperationCatalogBuilder().AddSignalRClientHub("bad name", url, hub => hub.Invoke<object>("Ping")));
        Assert.Throws<AgentSurfaceConfigurationException>(() => new OperationCatalogBuilder().AddSignalRClientHub("management", url, _ => { }));
    }

    private OperationCatalog Catalog(string? token, Action<SignalRClientHubBuilder> configure) =>
        new OperationCatalogBuilder()
            .AddSignalRClientHub("management", _hubUrl, hub =>
            {
                hub.Options.Timeout = TimeSpan.FromSeconds(10);
                if (token is not null)
                {
                    hub.Options.ConfigureConnection = (connection, _) => connection.AccessTokenProvider = () => Task.FromResult<string?>(token);
                }

                configure(hub);
            })
            .Build();

    private static ValueTask<OperationInvocationResult> InvokeAsync(
        OperationCatalog catalog,
        string operationName,
        Dictionary<string, JsonElement> inputs,
        CancellationToken cancellationToken = default)
    {
        var operation = Assert.Single(catalog.Operations, operation => operation.Name == operationName);
        return new OperationInvoker(
            new ServiceCollection().BuildServiceProvider(),
            policies: [new DangerousOperationConfirmationPolicy((_, _, _) => ValueTask.FromResult(true))])
            .InvokeAsync(operation, inputs, cancellationToken);
    }

    private static JsonElement Raw(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private Task WaitForDisconnectsAsync(int expected) => WaitForAsync(() => _state.Disconnected >= expected);

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the server to observe the connection change.");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    public sealed record OrdersRequest(int Take);

    public sealed record OrdersResult(int Count, string? User);

    public sealed class HubState
    {
        private int _connected;
        private int _disconnected;

        public int Connected => Volatile.Read(ref _connected);

        public int Disconnected => Volatile.Read(ref _disconnected);

        public System.Collections.Concurrent.ConcurrentBag<(bool WebSocket, string Header, bool QueryToken)> AuthorizationHeaders { get; } = [];

        public volatile bool HangStarted;

        public volatile bool HangCancelled;

        public void OnConnected() => Interlocked.Increment(ref _connected);

        public void OnDisconnected() => Interlocked.Increment(ref _disconnected);
    }

    [Authorize]
    public sealed class ManagementHub(HubState state) : Hub
    {
        public override Task OnConnectedAsync()
        {
            state.OnConnected();
            return base.OnConnectedAsync();
        }

        public override Task OnDisconnectedAsync(Exception? exception)
        {
            state.OnDisconnected();
            return base.OnDisconnectedAsync(exception);
        }

        public async Task<OrdersResult> GetOrders(OrdersRequest request)
        {
            await Clients.Caller.SendAsync("Progress", request.Take);
            await Clients.Caller.SendAsync("Ignored", "not captured");
            return new OrdersResult(request.Take, Context.User?.Identity?.Name);
        }

        public Task Ping() => Task.CompletedTask;

        public async Task<int> Report()
        {
            await Clients.Caller.SendAsync("Detail", new { Count = 2, Secret = "ssn-123" });
            await Clients.Caller.SendAsync("Detail", "not an object");
            await Clients.Caller.SendAsync("Pair", "a", 7);
            return 1;
        }

        public Task Fail() => throw new HubException("denied on purpose");

        public async Task Hang()
        {
            state.HangStarted = true;
            try
            {
                await Task.Delay(Timeout.Infinite, Context.ConnectionAborted);
            }
            catch (OperationCanceledException)
            {
                state.HangCancelled = true;
                throw;
            }
        }

        public async IAsyncEnumerable<int> Numbers([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            for (var index = 0; ; index++)
            {
                yield return index;
                await Task.Delay(5, cancellationToken);
            }
        }

        public async IAsyncEnumerable<int> Slow([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            yield return 0;
            await Task.Delay(Timeout.Infinite, Context.ConnectionAborted);
        }
    }

    private sealed class TokenHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var token = Request.Query["access_token"].FirstOrDefault()
                ?? Request.Headers.Authorization.FirstOrDefault()?.Replace("Bearer ", string.Empty, StringComparison.Ordinal);
            if (token != ValidToken)
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice")], "token");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), "token")));
        }
    }
}







