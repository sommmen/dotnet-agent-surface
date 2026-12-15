using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using static DotNetAgentSurface.Hosting.Tests.Integration.AgentSurfaceCliHostServeTests;

namespace DotNetAgentSurface.Hosting.Tests.Integration;

[Collection(nameof(AgentSurfaceCliHostTests))]
public sealed class AgentSurfaceCliHostServeMcpTests : IDisposable
{
    private const string StaleMessage = "Build output changed. Prepare a new snapshot and restart this serve session.";

    private readonly Dictionary<string, string?> _saved = [];
    private readonly string _root = Path.Combine(Path.GetTempPath(), "das-mcp-" + Guid.NewGuid().ToString("N"));

    public AgentSurfaceCliHostServeMcpTests()
    {
        foreach (var name in new[] { "DOTNET_ENVIRONMENT", "ASPNETCORE_ENVIRONMENT", "TEST_SERVE_TOKEN", "TEST_SERVE_ALLOW_PRODUCTION" })
        {
            _saved[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, null);
        }

        Ops.MaxRunning = 0;
        Ops.Running = 0;
    }

    public void Dispose()
    {
        foreach (var (name, value) in _saved)
        {
            Environment.SetEnvironmentVariable(name, value);
        }

        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task Initialize_list_and_call_succeed_and_only_json_rpc_reaches_the_output_stream()
    {
        var originalOut = Console.Out;
        var originalError = Console.Error;
        var consoleError = new StringWriter();
        Console.SetError(consoleError);
        try
        {
            await using var session = McpSession.Start(
                () =>
                {
                    Console.Out.WriteLine("factory noise");
                    return Services();
                },
                useConsoleError: true);
            await session.InitializeAsync();

            var tools = await session.RequestAsync("tools/list", new { });
            var call = await session.CallToolAsync("noisy");
            await session.CompleteInputAsync();
            var exitCode = await session.ExitCodeAsync();

            Assert.Equal(0, exitCode);
            var names = tools.GetProperty("result").GetProperty("tools").EnumerateArray().Select(tool => tool.GetProperty("name").GetString()).ToArray();
            Assert.Contains("noisy", names);
            Assert.Contains("ping", names);
            Assert.False(IsError(call));
            Assert.Equal("done", TextOf(call));
            Assert.NotEmpty(session.Lines);
            Assert.Empty(session.NonJsonRpcLines);
            Assert.DoesNotContain("noise", string.Concat(session.Lines));
            Assert.Contains("host noise", consoleError.ToString());
            Assert.Contains("factory noise", consoleError.ToString());
            Assert.Same(originalOut, Console.Out);
        }
        finally
        {
            Console.SetError(originalError);
        }
    }

    [Theory]
    [InlineData("ping", "pong")]
    [InlineData("pong-alias", "pong")]
    [InlineData("PING", "pong")]
    public async Task A_tool_is_called_by_exact_name_or_alias_through_the_guarded_wrapper(string name, string expected)
    {
        await using var session = McpSession.Start(Services);
        await session.InitializeAsync();

        var call = await session.CallToolAsync(name);

        Assert.False(IsError(call));
        Assert.Equal(expected, TextOf(call));
    }

    [Fact]
    public async Task Each_call_gets_its_own_scope_from_one_lazy_root()
    {
        var rootBuilds = 0;
        var probes = new List<ScopeProbe>();
        await using var session = McpSession.Start(() =>
        {
            rootBuilds++;
            return new ServiceCollection()
                .AddScoped<Ops>()
                .AddSingleton<CliCredentialAccessor>()
                .AddScoped(_ => { var probe = new ScopeProbe(); probes.Add(probe); return probe; })
                .BuildServiceProvider();
        });
        await session.InitializeAsync();
        await session.RequestAsync("tools/list", new { });
        Assert.Equal(0, rootBuilds);

        var first = TextOf(await session.CallToolAsync("scope-id"));
        var second = TextOf(await session.CallToolAsync("scope-id"));
        await session.CompleteInputAsync();
        await session.ExitCodeAsync();

        Assert.Equal(1, rootBuilds);
        Assert.NotEqual(first, second);
        Assert.All(probes, probe => Assert.True(probe.Disposed));
        Assert.Equal(2, probes.Count);
    }

    [Fact]
    public async Task A_dangerous_tool_needs_confirmation_metadata()
    {
        await using var session = McpSession.Start(Services);
        await session.InitializeAsync();

        var refused = await session.CallToolAsync("wipe");
        var confirmedOnly = await session.CallToolAsync("wipe", meta: new { ConfirmationKey = new { confirmed = true } });
        var allowed = await session.CallToolAsync("wipe", meta: new { ConfirmationKey = new { dangerousConfirmed = true } });
        var archived = await session.CallToolAsync("archive", meta: new { ConfirmationKey = new { confirmed = true } });

        Assert.True(IsError(refused));
        Assert.True(IsError(confirmedOnly));
        Assert.False(IsError(allowed));
        Assert.Equal("wiped", TextOf(allowed));
        Assert.Equal("archived", TextOf(archived));
    }

    [Fact]
    public async Task A_custom_policy_denial_is_a_tool_error_and_serving_continues()
    {
        await using var session = McpSession.Start(Services, configure: options => options.Policies.Add(new DenyBlockedTitle()));
        await session.InitializeAsync();

        var blocked = await session.CallToolAsync("add-task", new { title = "blocked" });
        var fine = await session.CallToolAsync("add-task", new { title = "fine" });

        Assert.True(IsError(blocked));
        Assert.Contains("title is blocked", TextOf(blocked));
        Assert.False(IsError(fine));
        Assert.Equal("added fine", TextOf(fine));
    }

    [Fact]
    public async Task The_credential_comes_from_call_metadata_then_environment_then_resolver_and_the_accessor_is_cleared()
    {
        var accessor = new CliCredentialAccessor();
        var resolverCalls = 0;
        await using var session = McpSession.Start(
            () => Services(services => services.AddSingleton(accessor)),
            configure: options => options.Credential = new()
            {
                Flag = "--token",
                EnvironmentVariable = "TEST_SERVE_TOKEN",
                Accessor = accessor,
                Resolver = (_, _) => ValueTask.FromResult<string?>($"minted-{++resolverCalls}"),
            });
        await session.InitializeAsync();

        var fromMeta = await session.CallToolAsync("who", meta: new { CredentialKey = "from-meta" });
        var afterMeta = accessor.Credential;
        Environment.SetEnvironmentVariable("TEST_SERVE_TOKEN", "from-env");
        var fromEnvironment = await session.CallToolAsync("whoami");
        Environment.SetEnvironmentVariable("TEST_SERVE_TOKEN", null);
        var fromResolver = await session.CallToolAsync("whoami");
        var nonString = await session.CallToolAsync("whoami", meta: new { CredentialKey = 5 });

        Assert.Equal("credential=from-meta;accessor=from-meta", TextOf(fromMeta));
        Assert.Null(afterMeta);
        Assert.Equal("credential=from-env;accessor=from-env", TextOf(fromEnvironment));
        Assert.Equal("credential=minted-1;accessor=minted-1", TextOf(fromResolver));
        Assert.Equal("credential=minted-2;accessor=minted-2", TextOf(nonString));
        Assert.Null(accessor.Credential);
    }

    [Theory]
    [InlineData("ping")]
    [InlineData("pong-alias")]
    [InlineData("whoami")]
    public async Task A_stale_build_refuses_the_call_by_name_and_alias_without_running_anything(string name)
    {
        var accessor = new CliCredentialAccessor();
        var probes = new List<ScopeProbe>();
        var snapshot = await PrepareSnapshotAsync();
        await using var session = McpSession.Start(
            () => Services(services => services.AddSingleton(accessor).AddScoped(_ => { var probe = new ScopeProbe(); probes.Add(probe); return probe; })),
            configure: options => options.Credential = new() { Flag = "--token", Accessor = accessor },
            snapshot: snapshot);
        await session.InitializeAsync();

        var fresh = await session.CallToolAsync("ping");
        await File.WriteAllBytesAsync(Path.Combine(_root, "source", "app.dll"), [9, 9, 9, 9, 9], TestContext.Current.CancellationToken);
        var scopesBefore = probes.Count;
        var stale = await session.CallToolAsync(name, meta: new { CredentialKey = "secret" });
        var again = await session.CallToolAsync("ping");
        await session.CompleteInputAsync();
        var exitCode = await session.ExitCodeAsync();

        Assert.Equal(0, exitCode);
        Assert.Equal("pong", TextOf(fresh));
        Assert.True(IsError(stale));
        Assert.Equal(StaleMessage, TextOf(stale));
        Assert.True(IsError(again));
        Assert.Equal(StaleMessage, TextOf(again));
        Assert.Equal(1, scopesBefore);
        Assert.Equal(scopesBefore, probes.Count);
        Assert.Null(accessor.Credential);
        Assert.Empty(session.NonJsonRpcLines);
        Assert.DoesNotContain("secret", string.Concat(session.Lines));
    }

    [Fact]
    public async Task Serving_without_a_snapshot_exits_two_when_one_is_required()
    {
        await using var session = McpSession.Start(Services, requireSnapshot: true);

        var exitCode = await session.ExitCodeAsync();

        Assert.Equal(2, exitCode);
        Assert.Contains("prepared snapshot", session.Error);
        Assert.Empty(session.Lines);
    }

    [Fact]
    public async Task The_environment_guard_refuses_before_anything_is_built()
    {
        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Production");
        var builds = 0;
        await using var session = McpSession.Start(() => { builds++; return Services(); }, configure: options => options.Environment = Guard());

        var exitCode = await session.ExitCodeAsync();

        Assert.Equal(1, exitCode);
        Assert.Contains("Refusing to run against Production.", session.Error);
        Assert.Equal(0, builds);
        Assert.Empty(session.Lines);
    }

    [Fact]
    public async Task The_credential_flag_is_rejected_at_startup()
    {
        await using var session = McpSession.Start(Services, configure: options => options.Credential = new() { Flag = "--token" }, args: ["--token", "secret"]);

        var exitCode = await session.ExitCodeAsync();

        Assert.Equal(2, exitCode);
        Assert.DoesNotContain("secret", session.Error);
    }

    [Fact]
    public async Task Idle_timeout_returns_zero_while_the_input_stays_open()
    {
        var stopwatch = Stopwatch.StartNew();
        await using var session = McpSession.Start(Services, idle: TimeSpan.FromMilliseconds(400));
        await session.InitializeAsync();
        await session.CallToolAsync("ping");

        var exitCode = await session.ExitCodeAsync();

        Assert.Equal(0, exitCode);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"took {stopwatch.Elapsed}");
        Assert.Contains("Idle", session.Error);
    }

    [Fact]
    public async Task Idle_timeout_does_not_fire_during_a_call_that_outlasts_it()
    {
        await using var session = McpSession.Start(Services, idle: TimeSpan.FromMilliseconds(300));
        await session.InitializeAsync();

        var call = await session.CallToolAsync("slow");
        var exitCode = await session.ExitCodeAsync();

        Assert.False(IsError(call));
        Assert.Equal("slept", TextOf(call));
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task End_of_input_returns_zero()
    {
        await using var session = McpSession.Start(Services);
        await session.InitializeAsync();

        await session.CompleteInputAsync();

        Assert.Equal(0, await session.ExitCodeAsync());
    }

    [Fact]
    public async Task Cancellation_returns_130()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await using var session = McpSession.Start(Services, cancellation: cancellation.Token);
        await session.InitializeAsync();

        await cancellation.CancelAsync();

        Assert.Equal(130, await session.ExitCodeAsync());
    }

    [Fact]
    public async Task Concurrent_calls_are_serialised_and_use_distinct_scopes()
    {
        await using var session = McpSession.Start(Services);
        await session.InitializeAsync();

        var calls = await Task.WhenAll(session.CallToolAsync("overlap"), session.CallToolAsync("overlap"), session.CallToolAsync("overlap"));

        Assert.Equal(1, Ops.MaxRunning);
        Assert.Equal(3, calls.Select(TextOf).Distinct().Count());
        Assert.All(calls, call => Assert.False(IsError(call)));
    }

    private async Task<string> PrepareSnapshotAsync()
    {
        var source = Path.Combine(_root, "source");
        Directory.CreateDirectory(source);
        await File.WriteAllBytesAsync(Path.Combine(source, "app.dll"), [1, 2, 3, 4], TestContext.Current.CancellationToken);
        var snapshot = Path.Combine(_root, "snapshot");
        await ServeSnapshot.PrepareAsync(Path.Combine(source, "app.dll"), snapshot, null, TestContext.Current.CancellationToken);
        return snapshot;
    }

    private static bool IsError(JsonElement response) =>
        response.GetProperty("result").TryGetProperty("isError", out var flag) && flag.GetBoolean();

    private static string TextOf(JsonElement response) =>
        response.GetProperty("result").GetProperty("content").EnumerateArray().First().GetProperty("text").GetString()!.Trim();

    private sealed class McpSession : IAsyncDisposable
    {
        private readonly Pipe _toServer = new();
        private readonly Pipe _fromServer = new();
        private readonly Stream _client;
        private readonly Task<int> _server;
        private readonly Task _reader;
        private readonly StringWriter _error = new();
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
        private readonly SemaphoreSlim _write = new(1, 1);
        private readonly List<string> _lines = [];
        private readonly List<string> _nonJsonRpcLines = [];
        private int _nextId;

        private McpSession(
            Func<IServiceProvider> services,
            Action<AgentSurfaceCliHostOptions>? configure,
            string[]? args,
            TimeSpan? idle,
            CancellationToken? cancellation,
            bool useConsoleError,
            bool requireSnapshot,
            string? snapshot)
        {
            _client = _toServer.Writer.AsStream();
            _server = AgentSurfaceCliHost.ServeAsync(
                args ?? [],
                Catalog,
                services,
                options =>
                {
                    if (!useConsoleError)
                    {
                        options.Error = _error;
                    }

                    options.HandleCancelKeyPress = false;
                    configure?.Invoke(options);
                },
                new AgentSurfaceCliServeOptions
                {
                    Protocol = AgentSurfaceCliServeProtocol.McpStdio,
                    InputStream = _toServer.Reader.AsStream(),
                    OutputStream = _fromServer.Writer.AsStream(),
                    RequireSnapshot = requireSnapshot || snapshot is not null,
                    SnapshotDirectoryOverride = snapshot,
                    EntryFileNameOverride = snapshot is null ? null : "app.dll",
                    IdleTimeout = idle ?? TimeSpan.FromMinutes(5),
                },
                cancellation ?? TestContext.Current.CancellationToken);
            _server = CompleteOutputAfterAsync(_server);
            _reader = Task.Run(ReadAsync);
        }

        internal string[] Lines { get { lock (_lines) { return [.. _lines]; } } }

        internal string[] NonJsonRpcLines { get { lock (_lines) { return [.. _nonJsonRpcLines]; } } }

        internal string Error => _error.ToString();

        internal static McpSession Start(
            Func<IServiceProvider> services,
            Action<AgentSurfaceCliHostOptions>? configure = null,
            string[]? args = null,
            TimeSpan? idle = null,
            CancellationToken? cancellation = null,
            bool useConsoleError = false,
            bool requireSnapshot = false,
            string? snapshot = null) =>
            new(services, configure, args, idle, cancellation, useConsoleError, requireSnapshot, snapshot);

        internal async Task InitializeAsync()
        {
            var response = await RequestAsync("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "test", version = "1.0" } });
            Assert.True(response.TryGetProperty("result", out _), response.GetRawText());
            await SendAsync(new { jsonrpc = "2.0", method = "notifications/initialized" });
        }

        internal async Task<JsonElement> CallToolAsync(string name, object? arguments = null, object? meta = null)
        {
            var parameters = new Dictionary<string, object?> { ["name"] = name, ["arguments"] = arguments ?? new { } };
            if (meta is not null)
            {
                parameters["_meta"] = Meta(meta);
            }

            return await RequestAsync("tools/call", parameters);
        }

        internal async Task<JsonElement> RequestAsync(string method, object parameters)
        {
            var id = Interlocked.Increment(ref _nextId);
            var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = completion;
            await SendAsync(new { jsonrpc = "2.0", id, method, @params = parameters });
            return await completion.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        }

        internal Task CompleteInputAsync() => _toServer.Writer.CompleteAsync().AsTask();

        internal async Task<int> ExitCodeAsync()
        {
            var exitCode = await _server.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            await _reader.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            return exitCode;
        }

        public async ValueTask DisposeAsync()
        {
            await _toServer.Writer.CompleteAsync();
            try
            {
                await _server.WaitAsync(TimeSpan.FromSeconds(10));
                await _reader.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
            }
        }

        private async Task<int> CompleteOutputAfterAsync(Task<int> server)
        {
            try
            {
                return await server;
            }
            finally
            {
                await _fromServer.Writer.CompleteAsync();
            }
        }

        private static Dictionary<string, object?> Meta(object meta)
        {
            var result = new Dictionary<string, object?>();
            foreach (var property in meta.GetType().GetProperties())
            {
                var key = property.Name switch
                {
                    "ConfirmationKey" => "io.dotnetagentsurface/confirmation",
                    "CredentialKey" => "io.dotnetagentsurface/credential",
                    var other => other,
                };
                result[key] = property.GetValue(meta);
            }

            return result;
        }

        private async Task SendAsync(object message)
        {
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message) + "\n");
            await _write.WaitAsync(TestContext.Current.CancellationToken);
            try
            {
                await _client.WriteAsync(bytes, TestContext.Current.CancellationToken);
                await _client.FlushAsync(TestContext.Current.CancellationToken);
            }
            finally
            {
                _write.Release();
            }
        }

        private async Task ReadAsync()
        {
            using var reader = new StreamReader(_fromServer.Reader.AsStream(), new UTF8Encoding(false));
            while (await reader.ReadLineAsync() is { } line)
            {
                lock (_lines)
                {
                    _lines.Add(line);
                }

                try
                {
                    using var document = JsonDocument.Parse(line);
                    var root = document.RootElement.Clone();
                    if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("jsonrpc", out var version) || version.GetString() != "2.0")
                    {
                        lock (_lines)
                        {
                            _nonJsonRpcLines.Add(line);
                        }

                        continue;
                    }

                    if (root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && _pending.TryRemove(id.GetInt32(), out var completion))
                    {
                        completion.TrySetResult(root);
                    }
                }
                catch (JsonException)
                {
                    lock (_lines)
                    {
                        _nonJsonRpcLines.Add(line);
                    }
                }
            }
        }
    }
}
