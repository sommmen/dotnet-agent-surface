using System.Collections.Concurrent;
using System.Text.Json;
using DotNetAgentSurface.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DotNetAgentSurface.SignalR.Tests.Unit;

public sealed class SignalRSessionConnectionReuseTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private Uri _baseUrl = null!;
    private RecordingState _state = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSignalR();
        builder.Services.AddSingleton<RecordingState>();
        _app = builder.Build();
        _app.MapHub<RecordingHub>("/hubs/a");
        _app.MapHub<RecordingHub>("/hubs/b");
        await _app.StartAsync(TestContext.Current.CancellationToken);
        _state = _app.Services.GetRequiredService<RecordingState>();
        _baseUrl = new Uri(_app.Urls.First());
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();

    [Fact]
    public async Task A_subscribe_then_unsubscribe_runs_on_one_connection_and_the_group_membership_follows()
    {
        await using var session = new TestSession();
        var catalog = Catalog(hub => hub.Options.ReuseConnectionInSession = true);

        var subscribed = await CallAsync<string>(catalog, "signalr-recording-subscribe", session, Raw("{\"group\":\"g\"}"));
        var delivered = await CallAsync<int>(catalog, "signalr-recording-broadcast", session, Raw("{\"group\":\"g\"}"));
        var unsubscribed = await CallAsync<string>(catalog, "signalr-recording-unsubscribe", session, Raw("{\"group\":\"g\"}"));
        var afterwards = await CallAsync<int>(catalog, "signalr-recording-broadcast", session, Raw("{\"group\":\"g\"}"));

        Assert.Equal(subscribed.Result, unsubscribed.Result);
        Assert.Equal(1, Assert.Single(delivered.Events).Arguments[0].GetInt32());
        Assert.Empty(afterwards.Events);
        Assert.Equal([subscribed.Result], _state.ConnectionIds.Distinct());
        Assert.Equal(1, _state.Connected);
        Assert.Equal(0, _state.Disconnected);
    }

    [Fact]
    public async Task Disposing_the_session_closes_the_connection()
    {
        var session = new TestSession();
        var catalog = Catalog(hub => hub.Options.ReuseConnectionInSession = true);
        await CallAsync<string>(catalog, "signalr-recording-connection-id", session);

        await session.DisposeAsync();

        await WaitForAsync(() => _state.Disconnected == 1);
    }

    [Fact]
    public async Task Without_the_option_each_call_gets_its_own_connection_even_in_a_session()
    {
        await using var session = new TestSession();
        var catalog = Catalog(_ => { });

        var first = await CallAsync<string>(catalog, "signalr-recording-connection-id", session);
        var second = await CallAsync<string>(catalog, "signalr-recording-connection-id", session);

        Assert.NotEqual(first.Result, second.Result);
        await WaitForAsync(() => _state.Disconnected == 2);
    }

    [Fact]
    public async Task Without_a_session_each_call_gets_its_own_connection_even_with_the_option()
    {
        var catalog = Catalog(hub => hub.Options.ReuseConnectionInSession = true);

        var first = await CallAsync<string>(catalog, "signalr-recording-connection-id", session: null);
        var second = await CallAsync<string>(catalog, "signalr-recording-connection-id", session: null);

        Assert.NotEqual(first.Result, second.Result);
        await WaitForAsync(() => _state.Disconnected == 2);
    }

    [Fact]
    public async Task A_connection_the_hub_dropped_is_replaced_by_the_next_call()
    {
        await using var session = new TestSession();
        var catalog = Catalog(hub => hub.Options.ReuseConnectionInSession = true);
        var first = await CallAsync<string>(catalog, "signalr-recording-connection-id", session);

        var dropped = await InvokeAsync(catalog, "signalr-recording-drop", session, null);
        Assert.False(dropped.Succeeded);
        await WaitForAsync(() => _state.Disconnected == 1);
        var second = await CallAsync<string>(catalog, "signalr-recording-connection-id", session);

        Assert.NotEqual(first.Result, second.Result);
        Assert.Equal(2, _state.Connected);
    }

    [Fact]
    public async Task A_connection_that_closed_between_calls_is_replaced_without_failing_the_next_call()
    {
        await using var session = new TestSession();
        var catalog = Catalog(hub => hub.Options.ReuseConnectionInSession = true);
        var first = await CallAsync<string>(catalog, "signalr-recording-connection-id", session);
        _state.Abort(first.Result!);
        await WaitForAsync(() => _state.Disconnected == 1);

        var second = await CallAsync<string>(catalog, "signalr-recording-connection-id", session);

        Assert.NotEqual(first.Result, second.Result);
    }

    [Fact]
    public async Task A_failing_hub_method_does_not_cost_the_connection()
    {
        await using var session = new TestSession();
        var catalog = Catalog(hub => hub.Options.ReuseConnectionInSession = true);
        var first = await CallAsync<string>(catalog, "signalr-recording-connection-id", session);

        var failure = await InvokeAsync(catalog, "signalr-recording-fail", session, null);
        var second = await CallAsync<string>(catalog, "signalr-recording-connection-id", session);

        Assert.False(failure.Succeeded);
        Assert.Equal(first.Result, second.Result);
    }

    [Fact]
    public async Task A_changed_url_gets_a_new_connection_and_the_old_one_is_closed()
    {
        await using var session = new TestSession();
        var path = new[] { "/hubs/a" };
        var catalog = new OperationCatalogBuilder()
            .AddSignalRClientHub("recording", _ => new Uri(_baseUrl, path[0]), hub =>
            {
                hub.Options.SafetyLevel = AgentSafetyLevel.Safe;
                hub.Options.ReuseConnectionInSession = true;
                hub.Invoke<string>("ConnectionId", method => method.OperationName = "connection-id");
            })
            .Build();

        var first = await CallAsync<string>(catalog, "connection-id", session);
        var again = await CallAsync<string>(catalog, "connection-id", session);
        path[0] = "/hubs/b";
        var moved = await CallAsync<string>(catalog, "connection-id", session);

        Assert.Equal(first.Result, again.Result);
        Assert.NotEqual(first.Result, moved.Result);
        await WaitForAsync(() => _state.Disconnected == 1);
    }

    [Fact]
    public async Task A_call_with_a_credential_gets_a_connection_of_its_own_unless_the_hub_opts_in_to_keeping_it()
    {
        await using var session = new TestSession();
        var catalog = Catalog(hub => hub.Options.ReuseConnectionInSession = true);

        var first = await CallAsync<string>(catalog, "signalr-recording-connection-id", session, credential: "token-one");
        var second = await CallAsync<string>(catalog, "signalr-recording-connection-id", session, credential: "token-one");
        var plain = await CallAsync<string>(catalog, "signalr-recording-connection-id", session);
        var plainAgain = await CallAsync<string>(catalog, "signalr-recording-connection-id", session);

        Assert.NotEqual(first.Result, second.Result);
        Assert.Equal(plain.Result, plainAgain.Result);
        await WaitForAsync(() => _state.Disconnected == 2);
    }

    [Fact]
    public async Task A_kept_credentialed_connection_is_reused_for_the_same_credential_and_replaced_when_it_changes()
    {
        await using var session = new TestSession();
        var catalog = Catalog(hub =>
        {
            hub.Options.ReuseConnectionInSession = true;
            hub.Options.KeepCredentialedConnection = true;
            hub.Options.ConfigureConnection = (connection, _) => connection.AccessTokenProvider = () => Task.FromResult<string?>("unused");
        });

        var first = await CallAsync<string>(catalog, "signalr-recording-connection-id", session, credential: "token-one");
        var same = await CallAsync<string>(catalog, "signalr-recording-connection-id", session, credential: "token-one");
        var changed = await CallAsync<string>(catalog, "signalr-recording-connection-id", session, credential: "token-two");
        var withoutCredential = await CallAsync<string>(catalog, "signalr-recording-connection-id", session);

        Assert.Equal(first.Result, same.Result);
        Assert.NotEqual(first.Result, changed.Result);
        Assert.NotEqual(changed.Result, withoutCredential.Result);
        await WaitForAsync(() => _state.Disconnected == 2);
    }

    [Fact]
    public async Task Caller_events_belong_to_the_call_that_asked_for_them_on_a_shared_connection()
    {
        await using var session = new TestSession();
        var catalog = Catalog(hub => hub.Options.ReuseConnectionInSession = true);

        var first = await CallAsync<int>(catalog, "signalr-recording-notify", session, Raw("{\"value\":1}"));
        await CallAsync<int>(catalog, "signalr-recording-quiet-notify", session, Raw("{\"value\":5}"));
        var second = await CallAsync<int>(catalog, "signalr-recording-notify", session, Raw("{\"value\":2}"));

        Assert.Equal(1, Assert.Single(first.Events).Arguments[0].GetInt32());
        Assert.Equal(2, Assert.Single(second.Events).Arguments[0].GetInt32());
    }

    [Fact]
    public async Task A_stream_on_a_shared_connection_leaves_it_usable()
    {
        await using var session = new TestSession();
        var catalog = Catalog(hub => hub.Options.ReuseConnectionInSession = true);
        var first = await CallAsync<string>(catalog, "signalr-recording-connection-id", session);

        var stream = await InvokeAsync(catalog, "signalr-recording-numbers", session, null);
        var second = await CallAsync<string>(catalog, "signalr-recording-connection-id", session);

        Assert.True(stream.Succeeded, stream.Error);
        Assert.Equal(first.Result, second.Result);
    }

    private OperationCatalog Catalog(Action<SignalRClientHubBuilder> configure) =>
        new OperationCatalogBuilder()
            .AddSignalRClientHub("recording", new Uri(_baseUrl, "/hubs/a"), hub =>
            {
                hub.Options.SafetyLevel = AgentSafetyLevel.Safe;
                hub.Options.Timeout = TimeSpan.FromSeconds(10);
                hub.Invoke<string>("ConnectionId");
                hub.Invoke<GroupRequest, string>("Subscribe");
                hub.Invoke<GroupRequest, string>("Unsubscribe");
                hub.Invoke<GroupRequest, int>("Broadcast", method => method.CaptureCallerEvent("Delivered"));
                hub.Invoke<ValueRequest, int>("Notify", method => method.CaptureCallerEvent("Pushed"));
                hub.Invoke<ValueRequest, int>("QuietNotify");
                hub.Invoke<object>("Drop");
                hub.Invoke<object>("Fail");
                hub.Stream<int>("Numbers", method => method.MaxItems = 3);
                configure(hub);
            })
            .Build();

    private async Task<SignalRClientInvocationResult<T>> CallAsync<T>(
        OperationCatalog catalog,
        string operation,
        IOperationSession? session,
        Dictionary<string, JsonElement>? inputs = null,
        string? credential = null)
    {
        var result = await InvokeAsync(catalog, operation, session, inputs, credential);
        Assert.True(result.Succeeded, result.Error);
        return Assert.IsType<SignalRClientInvocationResult<T>>(result.Value);
    }

    private static ValueTask<OperationInvocationResult> InvokeAsync(
        OperationCatalog catalog,
        string operation,
        IOperationSession? session,
        Dictionary<string, JsonElement>? inputs,
        string? credential = null)
    {
        var descriptor = Assert.Single(catalog.Operations, candidate => candidate.Name == operation);
        return new OperationInvoker(new ServiceCollection().BuildServiceProvider())
            .InvokeAsync(descriptor, inputs ?? [], TestContext.Current.CancellationToken, invocationContext: new OperationInvocationContext(Credential: credential) { Session = session });
    }

    private static Dictionary<string, JsonElement> Raw(string json) =>
        new() { ["request"] = JsonDocument.Parse(json).RootElement.Clone() };

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the server to observe the connection change.");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    public sealed record GroupRequest(string Group);

    public sealed record ValueRequest(int Value);

    public sealed class RecordingState
    {
        private int _connected;
        private int _disconnected;

        public ConcurrentQueue<string> ConnectionIds { get; } = [];

        public ConcurrentDictionary<string, HubCallerContext> Contexts { get; } = [];

        public int Connected => Volatile.Read(ref _connected);

        public int Disconnected => Volatile.Read(ref _disconnected);

        public void OnConnected(HubCallerContext context)
        {
            Interlocked.Increment(ref _connected);
            Contexts[context.ConnectionId] = context;
        }

        public void OnDisconnected() => Interlocked.Increment(ref _disconnected);

        public void Abort(string connectionId) => Contexts[connectionId].Abort();
    }

    public sealed class RecordingHub(RecordingState state) : Hub
    {
        public override Task OnConnectedAsync()
        {
            state.OnConnected(Context);
            return base.OnConnectedAsync();
        }

        public override Task OnDisconnectedAsync(Exception? exception)
        {
            state.OnDisconnected();
            return base.OnDisconnectedAsync(exception);
        }

        public string ConnectionId()
        {
            state.ConnectionIds.Enqueue(Context.ConnectionId);
            return Context.ConnectionId;
        }

        public async Task<string> Subscribe(GroupRequest request)
        {
            state.ConnectionIds.Enqueue(Context.ConnectionId);
            await Groups.AddToGroupAsync(Context.ConnectionId, request.Group);
            return Context.ConnectionId;
        }

        public async Task<string> Unsubscribe(GroupRequest request)
        {
            state.ConnectionIds.Enqueue(Context.ConnectionId);
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, request.Group);
            return Context.ConnectionId;
        }

        public async Task<int> Broadcast(GroupRequest request)
        {
            await Clients.Group(request.Group).SendAsync("Delivered", 1);
            return 0;
        }

        public async Task<int> Notify(ValueRequest request)
        {
            await Clients.Caller.SendAsync("Pushed", request.Value);
            return request.Value;
        }

        public async Task<int> QuietNotify(ValueRequest request)
        {
            await Clients.Caller.SendAsync("Pushed", request.Value);
            return request.Value;
        }

        public Task Drop()
        {
            Context.Abort();
            return Task.Delay(Timeout.Infinite, Context.ConnectionAborted);
        }

        public Task Fail() => throw new HubException("denied on purpose");

        public async IAsyncEnumerable<int> Numbers([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            for (var index = 0; index < 3; index++)
            {
                yield return index;
                await Task.Delay(5, cancellationToken);
            }
        }
    }

    private sealed class TestSession : IOperationSession, IAsyncDisposable
    {
        private readonly Dictionary<object, IAsyncDisposable> _state = [];

        public T GetOrAdd<T>(object key, Func<T> factory)
            where T : class, IAsyncDisposable
        {
            if (!_state.TryGetValue(key, out var existing))
            {
                _state[key] = existing = factory();
            }

            return (T)existing;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var item in _state.Values)
            {
                await item.DisposeAsync();
            }

            _state.Clear();
        }
    }
}
