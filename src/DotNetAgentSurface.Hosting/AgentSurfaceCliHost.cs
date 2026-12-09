using DotNetAgentSurface.CommandLine;
using DotNetAgentSurface.Core;

namespace DotNetAgentSurface.Hosting;

/// <summary>Options for <see cref="AgentSurfaceCliHost.RunAsync"/>.</summary>
public sealed class AgentSurfaceCliHostOptions
{
    /// <summary>Gets or sets the executable name used in generated skill documentation.</summary>
    public string? ExecutableName { get; set; }

    /// <summary>Gets or sets the generated skill name. Defaults to <see cref="ExecutableName"/>.</summary>
    public string? SkillName { get; set; }

    /// <summary>Gets or sets the generated skill description.</summary>
    public string? SkillDescription { get; set; }

    /// <summary>Gets or sets the default output directory of <c>generate</c> and <c>check</c>.</summary>
    public string SkillOutputDirectory { get; set; } = SkillGeneratorCommand.DefaultOutputDirectory;

    /// <summary>Gets or sets the default renderer. Defaults to <see cref="ToonAgentOutputRenderer"/>.</summary>
    public IAgentOutputRenderer? Renderer { get; set; }

    /// <summary>Gets the invocation policies applied in addition to <see cref="DangerousOperationConfirmationPolicy"/>.</summary>
    public List<IOperationInvocationPolicy> Policies { get; } = [];

    /// <summary>Gets or sets the writer for results. Defaults to the process standard output captured when the run starts.</summary>
    public TextWriter? Output { get; set; }

    /// <summary>Gets or sets the writer for errors. Defaults to <see cref="Console.Error"/>.</summary>
    public TextWriter? Error { get; set; }

    /// <summary>Gets or sets whether Ctrl+C cancels the token passed to operations. Defaults to <see langword="true"/>.</summary>
    public bool HandleCancelKeyPress { get; set; } = true;

    /// <summary>
    /// Gets or sets whether the provider returned by the factory is disposed when the run ends. Defaults to
    /// <see langword="true"/>; set it to <see langword="false"/> when the caller owns the provider.
    /// </summary>
    public bool DisposeServices { get; set; } = true;
}

/// <summary>
/// Hosts an <see cref="OperationCatalog"/> as a command-line program for an application that owns its own
/// composition root: lazy services, protected standard output, TOON by default and built-in skill generation.
/// </summary>
public static class AgentSurfaceCliHost
{
    /// <summary>
    /// Runs one command line and returns the process exit code. <paramref name="services"/> is invoked at most once,
    /// and only when an operation runs, so help, <c>generate</c>, <c>check</c> and <c>skill</c> commands never build
    /// the application graph. Anything else written to <see cref="Console.Out"/> during the run goes to standard
    /// error, and the original writer is restored afterwards.
    /// </summary>
    public static async Task<int> RunAsync(
        string[] args,
        OperationCatalog catalog,
        Func<IServiceProvider> services,
        Action<AgentSurfaceCliHostOptions>? configure = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(services);

        var options = new AgentSurfaceCliHostOptions();
        configure?.Invoke(options);

        var originalOut = Console.Out;
        var output = options.Output ?? originalOut;
        var error = options.Error ?? Console.Error;
        var lazy = new LazyServiceProvider(services);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ConsoleCancelEventHandler? onCancel = null;
        if (options.HandleCancelKeyPress)
        {
            onCancel = (_, eventArgs) =>
            {
                eventArgs.Cancel = true;
                cancellation.Cancel();
            };
            Console.CancelKeyPress += onCancel;
        }

        var exitCode = 0;
        Console.SetOut(Console.Error);
        try
        {
            try
            {
                var result = await ExecuteAsync(args ?? [], catalog, lazy, options, cancellation.Token).ConfigureAwait(false);
                var interactive = options.Output is null && !Console.IsOutputRedirected;
                Write(output, result.Output, result.IsVerbatimOutput ? interactive : true);
                Write(error, result.Error);
                exitCode = result.ExitCode;
            }
            catch (OperationCanceledException)
            {
                Write(error, "Operation was cancelled.");
                exitCode = 130;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Write(error, exception.Message);
                exitCode = 1;
            }
            finally
            {
                if (onCancel is not null)
                {
                    Console.CancelKeyPress -= onCancel;
                }
            }

            if (options.DisposeServices)
            {
                try
                {
                    await lazy.DisposeCreatedAsync().ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    Write(error, $"Failed to dispose services: {exception.Message}");
                    if (exitCode == 0)
                    {
                        exitCode = 1;
                    }
                }
            }
        }
        finally
        {
            Console.SetOut(originalOut);
        }

        return exitCode;
    }

    private static async Task<CommandLineExecutionResult> ExecuteAsync(
        string[] args,
        OperationCatalog catalog,
        LazyServiceProvider services,
        AgentSurfaceCliHostOptions options,
        CancellationToken cancellationToken)
    {
        if (SkillGeneratorCommand.CanHandle(args))
        {
            var name = options.SkillName ?? options.ExecutableName;
            var generation = name is null && options.SkillDescription is null
                ? null
                : CreateGeneration(name, options);
            return await SkillGeneratorCommand.ExecuteAsync(
                args,
                catalog,
                options.SkillOutputDirectory,
                cancellationToken,
                generation).ConfigureAwait(false);
        }

        var invoker = new OperationInvoker(services, policies: [new DangerousOperationConfirmationPolicy(), .. options.Policies]);
        var adapter = new OperationCommandLineAdapter(catalog, invoker, options.Renderer ?? new ToonAgentOutputRenderer());
        return await adapter.ExecuteAsync(args, cancellationToken).ConfigureAwait(false);
    }

    private static SkillGenerationOptions CreateGeneration(string? name, AgentSurfaceCliHostOptions options)
    {
        var executable = options.ExecutableName ?? name ?? DefaultSkillName(options.SkillOutputDirectory);
        var skillName = name ?? executable;
        return new SkillGenerationOptions(skillName, options.SkillDescription ?? $"Operate {skillName} through its generated CLI.", executable);
    }

    private static string DefaultSkillName(string outputDirectory)
    {
        var segment = Path.GetFileName(outputDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var sanitized = string.IsNullOrWhiteSpace(segment) ? string.Empty : System.Text.RegularExpressions.Regex.Replace(segment, "[^A-Za-z0-9._-]+", "-").Trim('-');
        return sanitized.Length == 0 ? "skill" : sanitized;
    }

    private static void Write(TextWriter writer, string? text, bool terminateWithNewline = true)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        writer.Write(text);
        if (terminateWithNewline && !text.EndsWith('\n'))
        {
            writer.Write('\n');
        }

        writer.Flush();
    }

    private sealed class LazyServiceProvider(Func<IServiceProvider> factory) : IServiceProvider
    {
        private readonly Lazy<IServiceProvider> _inner = new(factory, LazyThreadSafetyMode.ExecutionAndPublication);

        public object? GetService(Type serviceType) => _inner.Value.GetService(serviceType);

        public async ValueTask DisposeCreatedAsync()
        {
            if (!_inner.IsValueCreated)
            {
                return;
            }

            switch (_inner.Value)
            {
                case IAsyncDisposable asyncDisposable:
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    break;
                case IDisposable disposable:
                    disposable.Dispose();
                    break;
            }
        }
    }
}
