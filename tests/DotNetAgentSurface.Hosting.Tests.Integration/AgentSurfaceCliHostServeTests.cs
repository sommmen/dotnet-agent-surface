using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using DotNetAgentSurface.Core;
using Microsoft.Extensions.DependencyInjection;

namespace DotNetAgentSurface.Hosting.Tests.Integration;

[Collection(nameof(AgentSurfaceCliHostTests))]
public sealed class AgentSurfaceCliHostServeTests : IDisposable
{
    internal static readonly OperationCatalog Catalog = OperationCatalog.Discover(typeof(Ops));

    private readonly Dictionary<string, string?> _saved = [];

    public AgentSurfaceCliHostServeTests()
    {
        foreach (var name in new[] { "DOTNET_ENVIRONMENT", "ASPNETCORE_ENVIRONMENT", "TEST_SERVE_TOKEN", "TEST_SERVE_ALLOW_PRODUCTION" })
        {
            _saved[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    public void Dispose()
    {
        foreach (var (name, value) in _saved)
        {
            Environment.SetEnvironmentVariable(name, value);
        }
    }

    [Fact]
    public async Task Two_lines_share_one_lazy_root_but_use_distinct_scopes()
    {
        var rootBuilds = 0;
        var probes = new List<ScopeProbe>();
        var input = Lines("""{"operation":"scope-id"}""", """{"operation":"scope-id"}""", """{"command":"exit"}""");

        var result = await ServeAsync(
            input,
            () =>
            {
                rootBuilds++;
                return new ServiceCollection()
                    .AddScoped<Ops>()
                    .AddSingleton<CliCredentialAccessor>()
                    .AddScoped(_ => { var probe = new ScopeProbe(); probes.Add(probe); return probe; })
                    .BuildServiceProvider();
            });

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(1, rootBuilds);
        Assert.Equal(3, result.Responses.Count);
        var ids = result.Responses.Take(2).Select(line => Assert.IsType<string>(OutputOf(line))).ToArray();
        Assert.NotEqual(ids[0], ids[1]);
        Assert.Equal(2, probes.Count);
        Assert.All(probes, probe => Assert.True(probe.Disposed));
        Assert.Equal("""{"exitCode":0,"output":"bye"}""", result.Responses[2].GetRawText());
    }

    [Fact]
    public async Task The_root_is_not_built_until_the_first_operation_call()
    {
        var builds = 0;

        var result = await ServeAsync(Lines("""{"command":"exit"}"""), () => { builds++; return new ServiceCollection().BuildServiceProvider(); });

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(0, builds);
    }

    [Fact]
    public async Task The_environment_guard_refuses_like_run_async_before_anything_is_built()
    {
        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Production");
        var builds = 0;
        IServiceProvider Build() { builds++; return Services(); }
        void Configure(AgentSurfaceCliHostOptions options) => options.Environment = Guard();

        var served = await ServeAsync(Lines("""{"operation":"ping"}"""), Build, Configure);
        var oneShotError = new StringWriter();
        var oneShotExit = await AgentSurfaceCliHost.RunAsync(
            ["ping"],
            Catalog,
            Build,
            options => { options.Output = new StringWriter(); options.Error = oneShotError; options.HandleCancelKeyPress = false; Configure(options); },
            TestContext.Current.CancellationToken);

        Assert.Equal(1, served.ExitCode);
        Assert.Equal(oneShotExit, served.ExitCode);
        Assert.Equal(oneShotError.ToString(), served.Error);
        Assert.Contains("Refusing to run against Production.", served.Error);
        Assert.Empty(served.RawOutput);
        Assert.Equal(0, builds);
    }

    [Fact]
    public async Task A_dangerous_operation_is_refused_until_confirmed_and_yes_alone_is_not_approval()
    {
        var result = await ServeAsync(
            Lines(
                """{"operation":"wipe"}""",
                """{"operation":"wipe","yes":true}""",
                """{"operation":"wipe","confirm":true}""",
                """{"operation":"wipe","confirm":true,"yes":true}""",
                """{"operation":"archive","confirm":true}"""),
            Services);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal([1, 1, 1, 0, 0], result.Responses.Select(line => line.GetProperty("exitCode").GetInt32()));
        Assert.Equal("operation_failed", result.Responses[0].GetProperty("code").GetString());
        Assert.Contains("confirm", result.Responses[0].GetProperty("error").GetString());
        Assert.Equal("wiped", OutputOf(result.Responses[3]));
        Assert.Equal("archived", OutputOf(result.Responses[4]));
    }

    [Fact]
    public async Task A_custom_policy_denial_fails_the_call_and_serving_continues()
    {
        var result = await ServeAsync(
            Lines("""{"operation":"add-task","inputs":{"title":"blocked"}}""", """{"operation":"add-task","inputs":{"title":"fine"}}"""),
            Services,
            options => options.Policies.Add(new DenyBlockedTitle()));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(1, result.Responses[0].GetProperty("exitCode").GetInt32());
        Assert.Equal("operation_failed", result.Responses[0].GetProperty("code").GetString());
        Assert.Equal("title is blocked", result.Responses[0].GetProperty("error").GetString());
        Assert.Equal("added fine", OutputOf(result.Responses[1]));
    }

    [Fact]
    public async Task Filters_resolve_from_the_call_scope_and_add_a_side_effect_per_call()
    {
        var result = await ServeAsync(
            Lines("""{"operation":"ping"}""", """{"operation":"ping"}"""),
            () => Services(services => services.AddScoped<IOperationInvocationFilter, AuditFilter>()),
            options => options.ResolveFiltersFromServices = true);

        var audits = result.Responses.Take(2).Select(line => line.GetProperty("sideEffects").GetProperty("audit").GetString()).ToArray();
        Assert.All(audits, audit => Assert.False(string.IsNullOrEmpty(audit)));
        Assert.NotEqual(audits[0], audits[1]);
    }

    [Fact]
    public async Task The_credential_is_request_then_environment_then_resolver_and_the_accessor_is_always_cleared()
    {
        var accessor = new CliCredentialAccessor();
        var resolverCalls = 0;
        void Configure(AgentSurfaceCliHostOptions options) => options.Credential = new()
        {
            Flag = "--token",
            EnvironmentVariable = "TEST_SERVE_TOKEN",
            Accessor = accessor,
            Resolver = (_, _) => ++resolverCalls == 2
                ? throw new AgentSurfaceConfigurationException("no way to mint a credential")
                : ValueTask.FromResult<string?>("minted"),
        };
        IServiceProvider Build() => Services(services => services.AddSingleton(accessor));

        Environment.SetEnvironmentVariable("TEST_SERVE_TOKEN", "from-env");
        var withEnvironment = await ServeAsync(Lines("""{"operation":"whoami","credential":"from-request"}""", """{"operation":"whoami"}"""), Build, Configure);
        Environment.SetEnvironmentVariable("TEST_SERVE_TOKEN", null);
        var withResolver = await ServeAsync(Lines("""{"operation":"whoami"}""", """{"operation":"whoami"}""", """{"operation":"ping"}"""), Build, Configure);

        Assert.Equal("credential=from-request;accessor=from-request", OutputOf(withEnvironment.Responses[0]));
        Assert.Equal("credential=from-env;accessor=from-env", OutputOf(withEnvironment.Responses[1]));
        Assert.Equal("credential=minted;accessor=minted", OutputOf(withResolver.Responses[0]));
        Assert.Equal(2, withResolver.Responses[1].GetProperty("exitCode").GetInt32());
        Assert.Equal("no way to mint a credential", withResolver.Responses[1].GetProperty("error").GetString());
        Assert.Equal("pong", OutputOf(withResolver.Responses[2]));
        Assert.Equal(3, resolverCalls);
        Assert.Null(accessor.Credential);
    }

    [Fact]
    public async Task The_accessor_is_cleared_after_every_call()
    {
        var accessor = new CliCredentialAccessor();

        var result = await ServeAsync(
            Lines("""{"operation":"whoami","credential":"one"}""", """{"operation":"ping"}"""),
            () => Services(services => services.AddSingleton(accessor)),
            options => options.Credential = new() { Flag = "--token", Accessor = accessor });

        Assert.Equal("credential=one;accessor=one", OutputOf(result.Responses[0]));
        Assert.Equal("pong", OutputOf(result.Responses[1]));
        Assert.Null(accessor.Credential);
    }

    [Fact]
    public async Task The_credential_flag_is_rejected_at_startup()
    {
        var builds = 0;

        var result = await ServeAsync(
            Lines("""{"operation":"ping"}"""),
            () => { builds++; return Services(); },
            options => options.Credential = new() { Flag = "--token" },
            ["--token", "secret"]);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("per call", result.Error);
        Assert.DoesNotContain("secret", result.Error);
        Assert.Equal(0, builds);
    }

    [Fact]
    public async Task Bad_requests_get_an_error_line_and_serving_continues()
    {
        var oversize = "{\"operation\":\"ping\",\"inputs\":{\"x\":\"" + new string('x', 1_100_000) + "\"}}";

        var result = await ServeAsync(
            Lines(
                "{not json",
                "[]",
                string.Empty,
                """{"operation":"nope"}""",
                """{"operation":"list"}""",
                """{"operation":"ping","inputs":{"surprise":1}}""",
                """{"operation":"add-task"}""",
                oversize,
                """{"operation":"a list"}""",
                """{"operation":"ping"}"""),
            Services);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(9, result.Responses.Count);
        Assert.All(result.Responses.Take(7), line =>
        {
            Assert.Equal(2, line.GetProperty("exitCode").GetInt32());
            Assert.Equal("usage", line.GetProperty("code").GetString());
        });
        Assert.Contains("nope", result.Responses[2].GetProperty("error").GetString());
        Assert.Contains("ambiguous", result.Responses[3].GetProperty("error").GetString());
        Assert.Contains("surprise", result.Responses[4].GetProperty("error").GetString());
        Assert.Contains("title", result.Responses[5].GetProperty("error").GetString());
        Assert.Equal("a-list", OutputOf(result.Responses[7]));
        Assert.Equal("pong", OutputOf(result.Responses[8]));
    }

    [Fact]
    public async Task Console_output_written_by_an_operation_never_reaches_the_protocol_output()
    {
        var originalOut = Console.Out;
        var originalError = Console.Error;
        var consoleError = new StringWriter();
        Console.SetError(consoleError);
        try
        {
            var result = await ServeAsync(Lines("""{"operation":"noisy"}"""), Services, useConsoleError: true);

            Assert.Equal(0, result.ExitCode);
            Assert.DoesNotContain("host noise", result.RawOutput);
            Assert.Contains("host noise", consoleError.ToString());
            Assert.Equal("done", OutputOf(result.Responses[0]));
            Assert.Same(originalOut, Console.Out);
        }
        finally
        {
            Console.SetError(originalError);
        }
    }

    [Fact]
    public async Task Idle_timeout_returns_zero_while_the_input_stays_open()
    {
        var input = new PipeReader("""{"operation":"ping"}""");
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var result = await ServeAsync(input, Services, idle: TimeSpan.FromMilliseconds(300)).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            Assert.Equal(0, result.ExitCode);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3), $"took {stopwatch.Elapsed}");
            Assert.Equal("pong", OutputOf(result.Responses.Single()));
            Assert.Contains("Idle", result.Error);
        }
        finally
        {
            input.Complete();
        }
    }

    [Fact]
    public async Task Idle_timeout_does_not_fire_during_a_call_that_outlasts_it()
    {
        var result = await ServeAsync(
            Lines("""{"operation":"slow"}""", """{"command":"exit"}"""),
            Services,
            idle: TimeSpan.FromMilliseconds(200));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("slept", OutputOf(result.Responses[0]));
        Assert.Equal("bye", OutputOf(result.Responses[1]));
        Assert.DoesNotContain("Idle", result.Error);
    }

    [Fact]
    public async Task End_of_input_returns_zero_without_an_exit_command()
    {
        var result = await ServeAsync(Lines("""{"operation":"ping"}"""), Services);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("pong", OutputOf(result.Responses.Single()));
    }

    [Fact]
    public async Task Cancellation_returns_130()
    {
        var input = new PipeReader();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        try
        {
            var serving = ServeAsync(input, Services, cancellation: cancellation.Token);
            await Task.Delay(100, TestContext.Current.CancellationToken);
            await cancellation.CancelAsync();

            var result = await serving.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            Assert.Equal(130, result.ExitCode);
        }
        finally
        {
            input.Complete();
        }
    }

    [Fact]
    public void A_non_positive_idle_timeout_is_rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new AgentSurfaceCliServeOptions { IdleTimeout = TimeSpan.Zero });
        Assert.Throws<ArgumentOutOfRangeException>(() => new AgentSurfaceCliServeOptions { IdleTimeout = TimeSpan.FromSeconds(-1) });
    }

    [Fact]
    public async Task Serving_requires_a_snapshot_unless_the_caller_opts_out()
    {
        var error = new StringWriter();

        var exitCode = await AgentSurfaceCliHost.ServeAsync(
            [],
            Catalog,
            Services,
            options => { options.Error = error; options.HandleCancelKeyPress = false; },
            new AgentSurfaceCliServeOptions { Input = Lines("""{"command":"exit"}"""), Output = new StringWriter() },
            TestContext.Current.CancellationToken);

        Assert.Equal(2, exitCode);
        Assert.Contains("prepared snapshot", error.ToString());
    }

    private static string? OutputOf(JsonElement line) => line.GetProperty("output").GetString()?.Trim();

    private static PipeReader Lines(params string[] lines)
    {
        var reader = new PipeReader(lines);
        reader.Complete();
        return reader;
    }

    internal static AgentSurfaceCliEnvironmentGuard Guard()
    {
        var guard = new AgentSurfaceCliEnvironmentGuard { OverrideEnvironmentVariable = "TEST_SERVE_ALLOW_PRODUCTION", PinEnvironment = false };
        guard.RefusedEnvironments.Add("Production");
        return guard;
    }

    internal static IServiceProvider Services() => Services(null);

    internal static IServiceProvider Services(Action<IServiceCollection>? configure)
    {
        var services = new ServiceCollection().AddScoped<Ops>().AddScoped<ScopeProbe>().AddSingleton<CliCredentialAccessor>();
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static Task<ServeResult> ServeAsync(
        TextReader input,
        Func<IServiceProvider> services,
        Action<AgentSurfaceCliHostOptions>? configure = null,
        string[]? args = null,
        TimeSpan? idle = null,
        CancellationToken? cancellation = null,
        bool useConsoleError = false) =>
        ServeCoreAsync(input, services, configure, args, idle, cancellation, useConsoleError);

    private static async Task<ServeResult> ServeCoreAsync(
        TextReader input,
        Func<IServiceProvider> services,
        Action<AgentSurfaceCliHostOptions>? configure,
        string[]? args,
        TimeSpan? idle,
        CancellationToken? cancellation,
        bool useConsoleError)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await AgentSurfaceCliHost.ServeAsync(
            args ?? [],
            Catalog,
            services,
            options =>
            {
                if (!useConsoleError)
                {
                    options.Error = error;
                }

                options.HandleCancelKeyPress = false;
                configure?.Invoke(options);
            },
            new AgentSurfaceCliServeOptions { Input = input, Output = output, RequireSnapshot = false, IdleTimeout = idle ?? TimeSpan.FromMinutes(5) },
            cancellation ?? TestContext.Current.CancellationToken);
        var lines = output.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .ToList();
        return new ServeResult(exitCode, lines, output.ToString(), error.ToString());
    }

    private sealed record ServeResult(int ExitCode, List<JsonElement> Responses, string RawOutput, string Error);

    // Blocks like an open stdin pipe until a line is sent or the pipe is completed.
    private sealed class PipeReader : TextReader
    {
        private readonly BlockingCollection<string> _chunks = [];
        private string _current = string.Empty;
        private int _position;

        public PipeReader(params string[] lines)
        {
            foreach (var line in lines)
            {
                _chunks.Add(line + "\n");
            }
        }

        public void Complete() => _chunks.CompleteAdding();

        public override int Read(char[] buffer, int index, int count)
        {
            while (_position >= _current.Length)
            {
                if (!_chunks.TryTake(out var next, Timeout.Infinite))
                {
                    return 0;
                }

                _current = next;
                _position = 0;
            }

            var length = Math.Min(count, _current.Length - _position);
            _current.CopyTo(_position, buffer, index, length);
            _position += length;
            return length;
        }
    }

    internal sealed class ScopeProbe : IDisposable
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");

        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }

    internal sealed class DenyBlockedTitle : IOperationInvocationPolicy
    {
        public ValueTask<OperationPolicyResult> EvaluateAsync(
            OperationDescriptor operation,
            IReadOnlyDictionary<string, JsonElement>? inputs,
            OperationConfirmation? confirmation = null,
            CancellationToken cancellationToken = default,
            OperationInvocationContext? invocationContext = null) =>
            new(inputs is not null && inputs.TryGetValue("title", out var title) && title.GetString() == "blocked"
                ? new OperationPolicyResult(false, "title is blocked")
                : new OperationPolicyResult(true, null));
    }

    private sealed class AuditFilter : OperationInvocationFilter
    {
        private readonly string _id = Guid.NewGuid().ToString("N");

        public override ValueTask<OperationInvocationResult> OnInvokedAsync(OperationInvocationFilterContext context, OperationInvocationResult result) =>
            new(result with { SideEffects = new Dictionary<string, object?> { ["audit"] = _id } });
    }

    internal sealed class Ops(ScopeProbe probe, CliCredentialAccessor accessor)
    {
        internal static int Running;
        internal static int MaxRunning;

        [AgentOperation("scope-id", "Returns the id of the current scope")]
        public string ScopeId() => probe.Id;

        [AgentOperation("ping", "Pings", Aliases = ["pong-alias"])]
        public string Ping() => "pong";

        [AgentOperation("add-task", "Adds a task")]
        public string AddTask(string title) => "added " + title;

        [AgentOperation("wipe", "Wipes everything", SafetyLevel = AgentSafetyLevel.Dangerous)]
        public string Wipe() => "wiped";

        [AgentOperation("archive", "Archives", SafetyLevel = AgentSafetyLevel.Confirm)]
        public string Archive() => "archived";

        [AgentOperation("whoami", "Returns the credential", Aliases = ["who"])]
        public string WhoAmI(OperationInvocationContext context) => $"credential={context.Credential};accessor={accessor.Credential}";

        [AgentOperation("noisy", "Writes to the console")]
        public string Noisy()
        {
            Console.Out.WriteLine("host noise");
            return "done";
        }

        [AgentOperation("slow", "Takes longer than the idle timeout")]
        public async Task<string> Slow()
        {
            await Task.Delay(700);
            return "slept";
        }

        [AgentOperation("overlap", "Records how many calls run at once")]
        public async Task<string> Overlap()
        {
            var running = Interlocked.Increment(ref Running);
            int seen;
            while (running > (seen = Volatile.Read(ref MaxRunning)) && Interlocked.CompareExchange(ref MaxRunning, running, seen) != seen)
            {
            }

            await Task.Delay(150);
            Interlocked.Decrement(ref Running);
            return $"scope={probe.Id}";
        }

        [AgentOperation("list", "Lists a", Category = "a")]
        public string ListA() => "a-list";

        [AgentOperation("list", "Lists b", Category = "b")]
        public string ListB() => "b-list";
    }
}
