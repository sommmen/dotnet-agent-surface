using DotNetAgentSurface.Core;
using Microsoft.Extensions.DependencyInjection;

namespace DotNetAgentSurface.Hosting.Tests.Integration;

[Collection(nameof(AgentSurfaceCliHostTests))]
[CollectionDefinition(nameof(AgentSurfaceCliHostTests), DisableParallelization = true)]
public sealed class AgentSurfaceCliHostTests
{
    private static readonly OperationCatalog Catalog = OperationCatalog.Discover(typeof(Ops));

    [Theory]
    [InlineData("--help")]
    [InlineData("skill", "generate", "--help")]
    public async Task Help_and_skill_commands_never_invoke_the_factory(params string[] args)
    {
        var result = await RunAsync(args, () => throw new InvalidOperationException("factory invoked"));

        Assert.DoesNotContain("factory invoked", result.Error);
    }

    [Fact]
    public async Task Factory_runs_once_and_result_defaults_to_toon_on_the_output_writer()
    {
        var calls = 0;
        var services = new ServiceCollection().AddSingleton(new Ops()).BuildServiceProvider();

        var result = await RunAsync(["ping"], () => { calls++; return services; }, options => options.DisposeServices = false);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(1, calls);
        Assert.Contains("pong", result.Output);
    }

    [Fact]
    public async Task Console_output_written_by_an_operation_goes_to_standard_error_and_is_restored()
    {
        var originalOut = Console.Out;
        var originalError = Console.Error;
        var consoleError = new StringWriter();
        Console.SetError(consoleError);
        try
        {
            var services = new ServiceCollection().AddSingleton(new Ops()).BuildServiceProvider();
            var result = await RunAsync(["noisy"], () => services, configure: null, useConsoleError: true);

            Assert.Equal(0, result.ExitCode);
            Assert.DoesNotContain("host noise", result.Output);
            Assert.Contains("host noise", consoleError.ToString());
            Assert.Same(originalOut, Console.Out);
        }
        finally
        {
            Console.SetError(originalError);
        }
    }

    [Fact]
    public async Task Created_provider_is_disposed_unless_the_caller_owns_it()
    {
        var owned = new DisposableProvider();
        await RunAsync(["ping"], () => owned);
        Assert.True(owned.Disposed);

        var callerOwned = new DisposableProvider();
        await RunAsync(["ping"], () => callerOwned, options => options.DisposeServices = false);
        Assert.False(callerOwned.Disposed);
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunAsync(
        string[] args,
        Func<IServiceProvider> services,
        Action<AgentSurfaceCliHostOptions>? configure = null,
        bool useConsoleError = false)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await AgentSurfaceCliHost.RunAsync(args, Catalog, services, options =>
        {
            options.Output = output;
            if (!useConsoleError)
            {
                options.Error = error;
            }

            configure?.Invoke(options);
        }, TestContext.Current.CancellationToken);
        return (exitCode, output.ToString(), error.ToString());
    }

    private sealed class DisposableProvider : IServiceProvider, IDisposable
    {
        public bool Disposed { get; private set; }

        public object? GetService(Type serviceType) => serviceType == typeof(Ops) ? new Ops() : null;

        public void Dispose() => Disposed = true;
    }

    private sealed class Ops
    {
        [AgentOperation("ping", "Pings")]
        public string Ping() => "pong";

        [AgentOperation("noisy", "Writes to the console")]
        public string Noisy()
        {
            Console.Out.WriteLine("host noise");
            return "done";
        }
    }
}
