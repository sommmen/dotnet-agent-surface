using System.Collections.Concurrent;
using System.Text.Json;
using DotNetAgentSurface.Core;
using DotNetAgentSurface.SignalR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DotNetAgentSurface.Hosting.Tests.Integration;

[Collection(nameof(AgentSurfaceCliHostTests))]
public sealed class ServeSignalRConnectionReuseTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private Uri _hubUrl = null!;
    private HubProbe _probe = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSignalR();
        builder.Services.AddSingleton<HubProbe>();
        _app = builder.Build();
        _app.MapHub<ProbeHub>("/hubs/probe");
        await _app.StartAsync(TestContext.Current.CancellationToken);
        _probe = _app.Services.GetRequiredService<HubProbe>();
        _hubUrl = new Uri(new Uri(_app.Urls.First()), "/hubs/probe");
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();

    [Fact]
    public async Task A_subscribe_then_unsubscribe_in_one_serve_session_share_a_connection_that_closes_on_exit()
    {
        var result = await ServeAsync(
            new ServeSettings(),
            Lines(
                """{"operation":"signalr-probe-subscribe","inputs":{"request":{"group":"orders"}}}""",
                """{"operation":"signalr-probe-broadcast","inputs":{"request":{"group":"orders"}}}""",
                """{"operation":"signalr-probe-unsubscribe","inputs":{"request":{"group":"orders"}}}""",
                """{"operation":"signalr-probe-broadcast","inputs":{"request":{"group":"orders"}}}""",
                """{"command":"exit"}"""));

        Assert.Equal(0, result.ExitCode);
        Assert.All(result.Responses.Take(4), response => Assert.Equal(0, response.GetProperty("exitCode").GetInt32()));
        var ids = _probe.ConnectionIds.ToArray();
        Assert.Equal(2, ids.Length);
        Assert.Single(ids.Distinct());
        Assert.Contains("Delivered", result.Responses[1].GetProperty("output").GetString());
        Assert.DoesNotContain("Delivered", result.Responses[3].GetProperty("output").GetString());
        Assert.Equal(1, _probe.Connected);
        await WaitForAsync(() => _probe.Disconnected == 1);
    }

    [Fact]
    public async Task Without_the_opt_in_every_call_in_a_serve_session_gets_its_own_connection()
    {
        var result = await ServeAsync(
            new ServeSettings(Reuse: false),
            Lines(
                """{"operation":"signalr-probe-subscribe","inputs":{"request":{"group":"orders"}}}""",
                """{"operation":"signalr-probe-unsubscribe","inputs":{"request":{"group":"orders"}}}""",
                """{"command":"exit"}"""));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(2, _probe.ConnectionIds.Distinct().Count());
        await WaitForAsync(() => _probe.Disconnected == 2);
    }

    [Fact]
    public async Task The_idle_timeout_closes_the_shared_connection()
    {
        using var input = new HoldingReader("""{"operation":"signalr-probe-subscribe","inputs":{"request":{"group":"orders"}}}""" + "\n");

        var result = await ServeAsync(new ServeSettings(Idle: TimeSpan.FromMilliseconds(500)), input).WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Idle for", result.Error);
        await WaitForAsync(() => _probe.Disconnected == 1);
    }

    [Fact]
    public async Task Cancellation_closes_the_shared_connection()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var input = new HoldingReader("""{"operation":"signalr-probe-subscribe","inputs":{"request":{"group":"orders"}}}""" + "\n");
        var serving = ServeAsync(new ServeSettings(Cancellation: cancellation.Token), input);
        await WaitForAsync(() => _probe.Connected == 1);

        await cancellation.CancelAsync();
        var result = await serving.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        Assert.Equal(130, result.ExitCode);
        await WaitForAsync(() => _probe.Disconnected == 1);
    }

    [Fact]
    public async Task A_per_call_credential_is_not_kept_on_a_shared_connection_unless_the_hub_opts_in()
    {
        var result = await ServeAsync(
            new ServeSettings(Credential: true),
            Lines(
                """{"operation":"signalr-probe-connection-id","credential":"invented-token"}""",
                """{"operation":"signalr-probe-connection-id","credential":"invented-token"}""",
                """{"operation":"signalr-probe-connection-id"}""",
                """{"operation":"signalr-probe-connection-id"}""",
                """{"command":"exit"}"""));

        Assert.Equal(0, result.ExitCode);
        var ids = _probe.ConnectionIds.ToArray();
        Assert.Equal(4, ids.Length);
        Assert.NotEqual(ids[0], ids[1]);
        Assert.Equal(ids[2], ids[3]);
        Assert.Equal(3, ids.Distinct().Count());
        await WaitForAsync(() => _probe.Disconnected == 3);
    }

    private Task<ServeResult> ServeAsync(ServeSettings settings, TextReader input)
    {
        var catalog = new OperationCatalogBuilder()
            .AddSignalRClientHub("probe", _hubUrl, hub =>
            {
                hub.Options.SafetyLevel = AgentSafetyLevel.Safe;
                hub.Options.Timeout = TimeSpan.FromSeconds(10);
                hub.Options.ReuseConnectionInSession = settings.Reuse;
                hub.Invoke<string>("ConnectionId");
                hub.Invoke<GroupRequest, string>("Subscribe");
                hub.Invoke<GroupRequest, string>("Unsubscribe");
                hub.Invoke<GroupRequest, int>("Broadcast", method => method.CaptureCallerEvent("Delivered"));
            })
            .Build();
        return ServeCoreAsync(catalog, input, settings);
    }

    private static async Task<ServeResult> ServeCoreAsync(OperationCatalog catalog, TextReader input, ServeSettings settings)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await AgentSurfaceCliHost.ServeAsync(
            [],
            catalog,
            () => new ServiceCollection().BuildServiceProvider(),
            options =>
            {
                options.Error = error;
                options.HandleCancelKeyPress = false;
                if (settings.Credential)
                {
                    options.Credential = new AgentSurfaceCliCredentialOptions();
                }
            },
            new AgentSurfaceCliServeOptions { Input = input, Output = output, RequireSnapshot = false, IdleTimeout = settings.Idle ?? TimeSpan.FromMinutes(5) },
            settings.Cancellation ?? TestContext.Current.CancellationToken);
        var lines = output.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .ToList();
        return new ServeResult(exitCode, lines, error.ToString());
    }

    private static StringReader Lines(params string[] lines) => new(string.Join('\n', lines) + "\n");

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the server to observe the connection change.");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    private sealed record ServeSettings(bool Reuse = true, TimeSpan? Idle = null, CancellationToken? Cancellation = null, bool Credential = false);

    private sealed record ServeResult(int ExitCode, List<JsonElement> Responses, string Error);

    public sealed record GroupRequest(string Group);

    // Serves its text and then blocks like an open stdin pipe.
    private sealed class HoldingReader(string text) : TextReader
    {
        private readonly ManualResetEventSlim _never = new(false);
        private int _position;

        public override int Read(char[] buffer, int index, int count)
        {
            if (_position >= text.Length)
            {
                _never.Wait();
                return 0;
            }

            var length = Math.Min(count, text.Length - _position);
            text.CopyTo(_position, buffer, index, length);
            _position += length;
            return length;
        }

        protected override void Dispose(bool disposing)
        {
            _never.Set();
            base.Dispose(disposing);
        }
    }

    public sealed class HubProbe
    {
        private int _connected;
        private int _disconnected;

        public ConcurrentQueue<string> ConnectionIds { get; } = [];

        public int Connected => Volatile.Read(ref _connected);

        public int Disconnected => Volatile.Read(ref _disconnected);

        public void OnConnected() => Interlocked.Increment(ref _connected);

        public void OnDisconnected() => Interlocked.Increment(ref _disconnected);
    }

    public sealed class ProbeHub(HubProbe probe) : Hub
    {
        public override Task OnConnectedAsync()
        {
            probe.OnConnected();
            return base.OnConnectedAsync();
        }

        public override Task OnDisconnectedAsync(Exception? exception)
        {
            probe.OnDisconnected();
            return base.OnDisconnectedAsync(exception);
        }

        public string ConnectionId()
        {
            probe.ConnectionIds.Enqueue(Context.ConnectionId);
            return Context.ConnectionId;
        }

        public async Task<string> Subscribe(GroupRequest request)
        {
            probe.ConnectionIds.Enqueue(Context.ConnectionId);
            await Groups.AddToGroupAsync(Context.ConnectionId, request.Group);
            return Context.ConnectionId;
        }

        public async Task<string> Unsubscribe(GroupRequest request)
        {
            probe.ConnectionIds.Enqueue(Context.ConnectionId);
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, request.Group);
            return Context.ConnectionId;
        }

        public async Task<int> Broadcast(GroupRequest request)
        {
            await Clients.Group(request.Group).SendAsync("Delivered", 1);
            return 0;
        }
    }
}
