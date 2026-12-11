using DotNetAgentSurface.CommandLine;
using DotNetAgentSurface.Core;
using Microsoft.Extensions.DependencyInjection;

namespace DotNetAgentSurface.Hosting.Tests.Integration;

[Collection(nameof(AgentSurfaceCliHostTests))]
public sealed class AgentSurfaceCliHostAdoptionTests : IDisposable
{
    private readonly Dictionary<string, string?> _saved = [];

    public AgentSurfaceCliHostAdoptionTests()
    {
        foreach (var name in new[] { "DOTNET_ENVIRONMENT", "ASPNETCORE_ENVIRONMENT", "TEST_CLI_TOKEN", "TEST_CLI_ALLOW_PRODUCTION" })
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Credential_flag_beats_environment_and_flows_to_the_operation_and_the_accessor(bool useFlag)
    {
        Environment.SetEnvironmentVariable("TEST_CLI_TOKEN", "from-env");
        var accessor = new CliCredentialAccessor();
        string[] args = useFlag ? ["--token", "from-flag", "whoami"] : ["whoami"];

        var result = await RunAsync(args, options => options.Credential = new() { Flag = "--token", EnvironmentVariable = "TEST_CLI_TOKEN", Accessor = accessor });

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(useFlag ? "from-flag" : "from-env", result.Output);
        Assert.Equal(useFlag ? "from-flag" : "from-env", accessor.Credential);
    }

    [Fact]
    public async Task Credential_resolver_runs_only_when_needed_and_never_for_help_or_generate()
    {
        var resolved = 0;
        var accessor = new CliCredentialAccessor();
        void Configure(AgentSurfaceCliHostOptions options) => options.Credential = new()
        {
            Resolver = (_, _) => { resolved++; return ValueTask.FromResult<string?>("minted"); },
            Accessor = accessor
        };

        await RunAsync(["--help"], Configure);
        await RunAsync(["whoami", "--help"], Configure);
        Assert.Equal(0, resolved);

        var result = await RunAsync(["whoami"], Configure);
        Assert.Contains("minted", result.Output);
        Assert.Equal("minted", accessor.Credential);
        Assert.Equal(1, resolved);

        resolved = 0;
        await RunAsync(["--token", "given", "whoami"], Configure);
        Assert.Equal(0, resolved);
    }

    [Fact]
    public async Task Consumer_flags_are_stripped_seen_by_the_callback_and_documented_in_the_skill()
    {
        string[]? seenArgs = null;
        var seenFlag = false;
        string? seenValue = null;
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            void Configure(AgentSurfaceCliHostOptions options)
            {
                options.Flags.Add(new("--auto-login", "Development only: sign in automatically"));
                options.Flags.Add(new("--tenant", "The tenant", "name"));
                options.Credential = new() { Flag = "--token", ValueName = "jwt", EnvironmentVariable = "TEST_CLI_TOKEN", Description = "Bearer token" };
                options.SkillName = "test-cli";
                options.SkillDescription = "Test";
                options.ExecutableName = "test-cli";
                options.OnFlagsParsed = context =>
                {
                    seenArgs = context.Args;
                    seenFlag = context.Flags.Has("--auto-login");
                    seenValue = context.Flags.Get("--tenant");
                };
            }

            var run = await RunAsync(["--auto-login", "--tenant=acme", "ping"], Configure);
            Assert.Equal(0, run.ExitCode);
            Assert.Equal(["ping"], seenArgs!);
            Assert.True(seenFlag);
            Assert.Equal("acme", seenValue);

            var generate = await RunAsync(["generate", "--out-dir", directory], Configure);
            Assert.Equal(0, generate.ExitCode);
            var skill = File.ReadAllText(Directory.GetFiles(directory, "SKILL.md", SearchOption.AllDirectories).Single());
            Assert.Contains("--token <jwt>", skill);
            Assert.Contains("TEST_CLI_TOKEN", skill);
            Assert.Contains("--auto-login", skill);
            Assert.Contains("--tenant <name>", skill);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task A_missing_value_for_a_consumer_flag_is_a_one_line_usage_error()
    {
        var result = await RunAsync(["ping", "--tenant"], options => options.Flags.Add(new("--tenant", null, "name")));

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("--tenant", result.Error);
    }

    [Fact]
    public async Task Service_filters_run_only_for_operations_and_resolve_lazily()
    {
        var filter = new RecordingFilter();
        var builds = 0;
        var services = () => { builds++; return new ServiceCollection().AddSingleton(new Ops()).AddSingleton<IOperationInvocationFilter>(filter).BuildServiceProvider(); };

        await RunAsync(["--help"], options => options.ResolveFiltersFromServices = true, services);
        Assert.Equal(0, builds);
        Assert.Empty(filter.Calls);

        var result = await RunAsync(["ping"], options => options.ResolveFiltersFromServices = true, services);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["invoking:ping", "invoked:ping"], filter.Calls);

        filter.Calls.Clear();
        await RunAsync(["ping"], null, services);
        Assert.Empty(filter.Calls);
    }

    [Theory]
    [InlineData("Production", null, true)]
    [InlineData("production-eu", null, true)]
    [InlineData("Production", "true", false)]
    [InlineData("Development", null, false)]
    public async Task Environment_guard_refuses_before_anything_is_built(string environment, string? overrideValue, bool refused)
    {
        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", environment);
        Environment.SetEnvironmentVariable("TEST_CLI_ALLOW_PRODUCTION", overrideValue);
        var built = 0;

        var result = await RunAsync(
            ["ping"],
            options => options.Environment = Guard(),
            () => { built++; return new ServiceCollection().AddSingleton(new Ops()).BuildServiceProvider(); },
            catalog: _ => { built++; return Catalog; });

        if (refused)
        {
            Assert.Equal(1, result.ExitCode);
            Assert.Equal(0, built);
            Assert.Equal($"Refusing to run against {environment}. Set TEST_CLI_ALLOW_PRODUCTION=true to override.", result.Error.Trim());
        }
        else
        {
            Assert.Equal(0, result.ExitCode);
        }
    }

    [Fact]
    public async Task Environment_guard_reads_dotnet_environment_first_and_skips_help()
    {
        Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", "Production");
        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Development");

        var refused = await RunAsync(["ping"], options => options.Environment = Guard());
        var help = await RunAsync(["--help"], options => options.Environment = Guard());

        Assert.Equal(1, refused.ExitCode);
        Assert.Equal(0, help.ExitCode);
    }

    [Fact]
    public async Task Environment_guard_pins_both_variables_with_the_default_environment()
    {
        var result = await RunAsync(["ping"], options => options.Environment = new AgentSurfaceCliEnvironmentGuard { DefaultEnvironment = "Development" });

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("Development", Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT"));
        Assert.Equal("Development", Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"));
    }

    [Theory]
    [InlineData("catalog")]
    [InlineData("services")]
    [InlineData("flags")]
    [InlineData("credential")]
    [InlineData("operation")]
    public async Task Configuration_errors_exit_2_with_the_message_only(string source)
    {
        var result = await RunAsync(
            [source == "operation" ? "bad" : "whoami"],
            options =>
            {
                if (source == "flags")
                {
                    options.OnFlagsParsed = _ => throw new AgentSurfaceConfigurationException("bad flags");
                }

                if (source == "credential")
                {
                    options.Credential = new() { Resolver = (_, _) => throw new AgentSurfaceConfigurationException("bad credential") };
                }
            },
            () => source == "services"
                ? throw new AgentSurfaceConfigurationException("bad services")
                : new ServiceCollection().AddSingleton(new Ops()).BuildServiceProvider(),
            catalog: _ => source == "catalog" ? throw new AgentSurfaceConfigurationException("bad catalog") : Catalog);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal($"bad {source switch { "operation" => "operation", _ => source }}", result.Error.Trim());
    }

    [Fact]
    public void IsCatalogOnly_recognizes_help_generate_check_skill_and_extra_commands()
    {
        Assert.True(AgentSurfaceCliHost.IsCatalogOnly([]));
        Assert.True(AgentSurfaceCliHost.IsCatalogOnly(["-h"]));
        Assert.True(AgentSurfaceCliHost.IsCatalogOnly(["ping", "--help"]));
        Assert.True(AgentSurfaceCliHost.IsCatalogOnly(["generate"]));
        Assert.True(AgentSurfaceCliHost.IsCatalogOnly(["check"]));
        Assert.True(AgentSurfaceCliHost.IsCatalogOnly(["skill", "check"]));
        Assert.True(AgentSurfaceCliHost.IsCatalogOnly(["--output", "json", "generate"]));
        Assert.True(AgentSurfaceCliHost.IsCatalogOnly(["routes"], ["routes", "route"]));
        Assert.True(AgentSurfaceCliHost.IsCatalogOnly(["--token", "x", "route", "a"], ["routes", "route"], [new CommandLineGlobalOption("--token")]));
        Assert.False(AgentSurfaceCliHost.IsCatalogOnly(["ping"]));
        Assert.False(AgentSurfaceCliHost.IsCatalogOnly(["routes"]));
    }

    [Fact]
    public async Task The_catalog_factory_sees_whether_the_command_is_catalog_only()
    {
        var seen = new List<bool>();

        await RunAsync(["--help"], null, catalog: context => { seen.Add(context.IsCatalogOnly); return Catalog; });
        await RunAsync(["ping"], null, catalog: context => { seen.Add(context.IsCatalogOnly); return Catalog; });

        Assert.Equal([true, false], seen);
    }

    [Fact]
    public async Task Catalog_and_services_factories_can_share_one_lazily_built_application()
    {
        var builds = 0;
        var app = new Lazy<IServiceProvider>(() => { builds++; return new ServiceCollection().AddSingleton(new Ops()).BuildServiceProvider(); });
        var resolverCalls = 0;
        void Configure(AgentSurfaceCliHostOptions options) => options.Credential = new()
        {
            Resolver = (_, _) => { resolverCalls++; return ValueTask.FromResult<string?>("minted"); }
        };

        async Task<int> Run(params string[] args)
        {
            var output = new StringWriter();
            return await AgentSurfaceCliHost.RunAsync(
                args,
                context => { _ = context.IsCatalogOnly ? null : app.Value; return Catalog; },
                _ => app.Value,
                options => { options.Output = output; options.Error = new StringWriter(); options.HandleCancelKeyPress = false; options.DisposeServices = false; Configure(options); },
                TestContext.Current.CancellationToken);
        }

        Assert.Equal(0, await Run("--help"));
        Assert.Equal(0, await Run("generate", "--out-dir", Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
        Assert.Equal(0, builds);
        Assert.Equal(0, resolverCalls);

        Assert.Equal(0, await Run("whoami"));
        Assert.Equal(1, builds);
        Assert.Equal(1, resolverCalls);
    }

[Fact]
    public async Task The_services_factory_sees_the_selected_operation_and_its_category_so_it_can_pick_a_graph()
    {
        var catalog = new OperationCatalogBuilder()
            .Add("job", "Runs a job", (Func<string>)(() => "job"), operation => operation.Category = "jobs")
            .Add("endpoint", "Calls an endpoint", (Func<string>)(() => "endpoint"), operation => operation.Category = "http")
            .Build();
        var seen = new List<(string? Operation, string? Category)>();

        async Task<int> Run(params string[] args) => await AgentSurfaceCliHost.RunAsync(
            args,
            context =>
            {
                Assert.Null(context.Operation);
                return catalog;
            },
            context =>
            {
                seen.Add((context.Operation?.Name, context.Category));
                return new ServiceCollection().BuildServiceProvider();
            },
            options => { options.Output = new StringWriter(); options.Error = new StringWriter(); options.HandleCancelKeyPress = false; options.ResolveFiltersFromServices = true; },
            TestContext.Current.CancellationToken);

        Assert.Equal(0, await Run("jobs", "job"));
        Assert.Equal(0, await Run("--output", "json", "http", "endpoint"));
        Assert.Equal(0, await Run("http", "--help"));
        Assert.Equal(2, await Run("http", "unknown"));

        Assert.Equal([("job", "jobs"), ("endpoint", "http")], seen);
    }

    [Fact]
    public async Task Skill_global_options_reach_generate_without_a_skill_name_or_description()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            var result = await RunAsync(["generate", "--out-dir", directory], options =>
            {
                options.SkillGlobalOptions.Add(new SkillGlobalOption("--region <name>", "Which region to use"));
                options.ExecutableName = "mytool";
            });

            Assert.Equal(0, result.ExitCode);
            Assert.Contains("--region <name>", File.ReadAllText(Directory.GetFiles(directory, "SKILL.md", SearchOption.AllDirectories).Single()));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }
    [Fact]
    public async Task A_credential_value_that_looks_like_help_does_not_bypass_the_environment_guard()
    {
        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Production");

        var guarded = await RunAsync(["--token", "-h", "ping"], options =>
        {
            options.Credential = new() { Flag = "--token" };
            options.Environment = Guard();
        });

        Assert.Equal(1, guarded.ExitCode);
        Assert.False(AgentSurfaceCliHost.IsCatalogOnly(["--token", "-h", "ping"], null, [new CommandLineGlobalOption("--token")]));
        Assert.True(AgentSurfaceCliHost.IsCatalogOnly(["--token", "x", "-h"], null, [new CommandLineGlobalOption("--token")]));
    }

    [Fact]
    public async Task Service_filters_keep_an_ambient_scope_set_synchronously_in_the_invokers_context()
    {
        var services = new ServiceCollection().AddSingleton(new Ops()).AddSingleton<IOperationInvocationFilter, AmbientScopeFilter>().BuildServiceProvider();

        var result = await RunAsync(["scope"], options => options.ResolveFiltersFromServices = true, () => services);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("scope=set", result.Output);
    }
    private static AgentSurfaceCliEnvironmentGuard Guard()
    {
        var guard = new AgentSurfaceCliEnvironmentGuard { OverrideEnvironmentVariable = "TEST_CLI_ALLOW_PRODUCTION", PinEnvironment = false };
        guard.RefusedEnvironments.Add("Production");
        return guard;
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunAsync(
        string[] args,
        Action<AgentSurfaceCliHostOptions>? configure,
        Func<IServiceProvider>? services = null,
        Func<AgentSurfaceCliContext, OperationCatalog>? catalog = null)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var provider = services ?? (() => new ServiceCollection().AddSingleton(new Ops()).BuildServiceProvider());
        var exitCode = await AgentSurfaceCliHost.RunAsync(
            args,
            catalog ?? (_ => Catalog),
            _ => provider(),
            options =>
            {
                options.Output = output;
                options.Error = error;
                options.HandleCancelKeyPress = false;
                configure?.Invoke(options);
            },
            TestContext.Current.CancellationToken);
        return (exitCode, output.ToString(), error.ToString());
    }

    private static readonly OperationCatalog Catalog = OperationCatalog.Discover(typeof(Ops));

    private sealed class AmbientScopeFilter : OperationInvocationFilter
    {
        public static readonly AsyncLocal<string?> Scope = new();

        public override ValueTask OnInvokingAsync(OperationInvocationFilterContext context)
        {
            Scope.Value = "set";
            return default;
        }
    }

    private sealed class RecordingFilter : OperationInvocationFilter
    {
        public List<string> Calls { get; } = [];

        public override ValueTask OnInvokingAsync(OperationInvocationFilterContext context)
        {
            Calls.Add("invoking:" + context.Operation.Name);
            return default;
        }

        public override ValueTask<OperationInvocationResult> OnInvokedAsync(OperationInvocationFilterContext context, OperationInvocationResult result)
        {
            Calls.Add("invoked:" + context.Operation.Name);
            return new(result);
        }
    }

    private sealed class Ops
    {
        [AgentOperation("ping", "Pings")]
        public string Ping() => "pong";

        [AgentOperation("whoami", "Returns the credential")]
        public string WhoAmI(OperationInvocationContext context) => "credential=" + context.Credential;

        [AgentOperation("scope", "Reports the ambient scope a filter set")]
        public string Scope() => "scope=" + (AmbientScopeFilter.Scope.Value ?? "missing");

        [AgentOperation("bad", "Fails with a configuration error")]
        public string Bad() => throw new AgentSurfaceConfigurationException("bad operation");
    }
}



