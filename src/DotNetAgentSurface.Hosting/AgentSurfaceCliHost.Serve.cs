using System.Text;
using DotNetAgentSurface.CommandLine;
using DotNetAgentSurface.Core;

namespace DotNetAgentSurface.Hosting;

public static partial class AgentSurfaceCliHost
{
    /// <summary>
    /// Serves many calls from one resident process. The catalog is built once, the service provider is built lazily on the
    /// first call, and every call runs in its own dependency-injection scope. <paramref name="services"/> receives a context
    /// with a <see langword="null"/> <see cref="AgentSurfaceCliContext.Operation"/>. Returns 0 on an exit request, end of
    /// input or idle timeout, 2 on a configuration error, 1 on a guard refusal or fatal error and 130 on cancellation.
    /// </summary>
    /// <remarks>
    /// The configured credential flag is rejected in <paramref name="args"/>; the credential is supplied per call (the
    /// <c>credential</c> request field), by its environment variable or by the resolver. Anything written to
    /// <see cref="Console.Out"/> while serving goes to standard error.
    /// </remarks>
    public static async Task<int> ServeAsync(
        string[] args,
        Func<AgentSurfaceCliContext, OperationCatalog> catalog,
        Func<AgentSurfaceCliContext, IServiceProvider> services,
        Action<AgentSurfaceCliHostOptions>? configure = null,
        AgentSurfaceCliServeOptions? serveOptions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(services);

        var options = new AgentSurfaceCliHostOptions();
        configure?.Invoke(options);
        ValidateOptions(options);
        serveOptions = ResolveServeOptions(serveOptions);
        var originalOut = Console.Out;
        var error = options.Error ?? Console.Error;
        var gate = GateServeSnapshot(serveOptions, error);
        if (!gate.Ok)
        {
            return 2;
        }

        var launch = new ServeLaunch
        {
            Args = args ?? [],
            Catalog = catalog,
            Services = services,
            Options = options,
            ServeOptions = serveOptions,
            Snapshot = gate.Snapshot,
            Output = serveOptions.Output ?? options.Output ?? originalOut,
            Error = error,
        };

        Console.SetOut(Console.Error);
        try
        {
            return await RunWithCancelHookAsync(launch, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    private static AgentSurfaceCliServeOptions ResolveServeOptions(AgentSurfaceCliServeOptions? serveOptions)
    {
        serveOptions ??= new AgentSurfaceCliServeOptions();
        if (!Enum.IsDefined(serveOptions.Protocol))
        {
            throw new ArgumentOutOfRangeException(nameof(serveOptions), serveOptions.Protocol, "Unknown serve protocol.");
        }

        return serveOptions;
    }

    private static async Task<int> RunWithCancelHookAsync(ServeLaunch launch, CancellationToken cancellationToken)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var onCancel = HookCancelKeyPress(launch.Options, cancellation);
        int exitCode;
        try
        {
            exitCode = await RunServeAsync(launch, cancellation.Token).ConfigureAwait(false);
        }
        finally
        {
            if (onCancel is not null)
            {
                Console.CancelKeyPress -= onCancel;
            }
        }

        return await DisposeServeServicesAsync(launch, exitCode).ConfigureAwait(false);
    }

    /// <summary>
    /// Copies a framework-dependent build output into <paramref name="snapshotDirectory"/> so a resident <c>serve</c> process can
    /// run from the copy and leave the original output free to rebuild. Run it as a short-lived command that exits, then start
    /// the returned assembly with <c>dotnet &lt;returned path&gt; serve ...</c>. A serve process that finds the original output
    /// changed refuses further calls with <c>stale_build</c>.
    /// </summary>
    /// <param name="sourceEntryAssemblyPath">The built entry assembly; its whole directory is copied.</param>
    /// <param name="snapshotDirectory">
    /// A directory that does not exist or is empty, outside the build output and not containing it. Delete it yourself after the
    /// serve process has stopped.
    /// </param>
    /// <param name="cancellationToken">Cancels the copy; the partial snapshot is removed.</param>
    /// <returns>The absolute path of the staged entry assembly.</returns>
    /// <exception cref="FileNotFoundException">The entry assembly does not exist.</exception>
    /// <exception cref="ArgumentException">The destination is not empty, or overlaps the build output.</exception>
    /// <exception cref="InvalidOperationException">The build output changed while it was copied, or contains a symbolic link or junction directory.</exception>
    public static Task<string> PrepareServeSnapshotAsync(string sourceEntryAssemblyPath, string snapshotDirectory, CancellationToken cancellationToken = default) =>
        ServeSnapshot.PrepareAsync(sourceEntryAssemblyPath, snapshotDirectory, null, cancellationToken);

    /// <summary>Serves like the overload that takes factories, with a prebuilt catalog and a services factory that takes no context.</summary>
    public static Task<int> ServeAsync(
        string[] args,
        OperationCatalog catalog,
        Func<IServiceProvider> services,
        Action<AgentSurfaceCliHostOptions>? configure = null,
        AgentSurfaceCliServeOptions? serveOptions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(services);

        return ServeAsync(args, _ => catalog, _ => services(), configure, serveOptions, cancellationToken);
    }

    private static void RejectStartupCredential(string[] args, AgentSurfaceCliHostOptions options)
    {
        if (options.Credential is not { } credential)
        {
            return;
        }

        var key = OperationNaming.ToMatchKey(credential.Flag.TrimStart('-'));
        foreach (var arg in args)
        {
            if (arg == "--")
            {
                break;
            }

            if (arg.StartsWith("--", StringComparison.Ordinal) && OperationNaming.ToMatchKey(arg[2..].Split('=', 2)[0]) == key)
            {
                throw new AgentSurfaceConfigurationException($"{credential.Flag} cannot be set when serving: pass the credential per call.");
            }
        }
    }

    private static ServeSnapshotGate GateServeSnapshot(AgentSurfaceCliServeOptions serveOptions, TextWriter error)
    {
        if (!serveOptions.RequireSnapshot)
        {
            return new ServeSnapshotGate(true, null, null);
        }

        var entryFileName = serveOptions.EntryFileNameOverride ?? Path.GetFileName(System.Reflection.Assembly.GetEntryAssembly()?.Location ?? string.Empty);
        var gate = ServeSnapshot.Gate(serveOptions.SnapshotDirectoryOverride ?? AppContext.BaseDirectory, entryFileName);
        if (!gate.Ok)
        {
            Write(error, gate.Message!);
        }

        return gate;
    }

    private static ConsoleCancelEventHandler? HookCancelKeyPress(AgentSurfaceCliHostOptions options, CancellationTokenSource cancellation)
    {
        if (!options.HandleCancelKeyPress)
        {
            return null;
        }

        ConsoleCancelEventHandler onCancel = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += onCancel;
        return onCancel;
    }

    private static async Task<int> RunServeAsync(ServeLaunch launch, CancellationToken cancellationToken)
    {
        try
        {
            return await StartServeAsync(launch, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Write(launch.Error, "Operation was cancelled.");
            return 130;
        }
        catch (AgentSurfaceConfigurationException exception)
        {
            Write(launch.Error, exception.Message);
            return 2;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Write(launch.Error, exception.Message);
            return 1;
        }
    }

    private static async Task<int> StartServeAsync(ServeLaunch launch, CancellationToken cancellationToken)
    {
        var options = launch.Options;
        var prepared = Prepare(launch.Args, options, resident: true);
        if (prepared.Refusal is not null)
        {
            Write(launch.Error, prepared.Refusal);
            return 1;
        }

        var context = prepared.Context!;
        RejectStartupCredential(context.Args, options);
        options.OnFlagsParsed?.Invoke(context);
        var fullCatalog = launch.Catalog(context) ?? throw new InvalidOperationException("The catalog factory returned null.");
        var lazy = new LazyServiceProvider(() => launch.Services(context));
        launch.Lazy = lazy;
        var invoker = CreateInvoker(lazy, options);
        var serveOptions = launch.ServeOptions;
        var mcp = serveOptions.Protocol == AgentSurfaceCliServeProtocol.McpStdio;
        var runtime = new ServeRuntime
        {
            Catalog = fullCatalog.ForSurface(mcp ? AgentSurface.Mcp : AgentSurface.Cli),
            Session = new ServeSession(context, options, lazy, launch.Snapshot),
            Invoker = invoker,
            Renderer = options.Renderer ?? new ToonAgentOutputRenderer(),
            Error = launch.Error,
            IdleTimeout = serveOptions.IdleTimeout,
        };

        try
        {
            return mcp
                ? await ServeMcpAsync(runtime, serveOptions.InputStream ?? Console.OpenStandardInput(), serveOptions.OutputStream ?? Console.OpenStandardOutput(), cancellationToken).ConfigureAwait(false)
                : await ServeJsonLinesAsync(runtime, serveOptions.Input ?? new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false)), launch.Output, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await runtime.Session.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<int> DisposeServeServicesAsync(ServeLaunch launch, int exitCode)
    {
        if (!launch.Options.DisposeServices || launch.Lazy is null)
        {
            return exitCode;
        }

        try
        {
            await launch.Lazy.DisposeCreatedAsync().ConfigureAwait(false);
            return exitCode;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Write(launch.Error, $"Failed to dispose services: {exception.Message}");
            return exitCode == 0 ? 1 : exitCode;
        }
    }

    private static async Task<int> ServeJsonLinesAsync(ServeRuntime runtime, TextReader input, TextWriter output, CancellationToken cancellationToken)
    {
        using var reader = new ServeLineReader(input);
        while (true)
        {
            var read = await ReadServeItemAsync(reader, runtime, cancellationToken).ConfigureAwait(false);
            if (read is not { IsEnd: false } item)
            {
                return 0;
            }

            var exitCode = await ProcessServeItemAsync(item, runtime, output, cancellationToken).ConfigureAwait(false);
            if (exitCode is { } code)
            {
                return code;
            }
        }
    }

    private static async Task<ServeLineReader.Item?> ReadServeItemAsync(ServeLineReader reader, ServeRuntime runtime, CancellationToken cancellationToken)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idle.CancelAfter(runtime.IdleTimeout);
        try
        {
            return await reader.ReadAsync(idle.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Write(runtime.Error, $"Idle for {runtime.IdleTimeout}; stopping.");
            return null;
        }
        catch (System.Threading.Channels.ChannelClosedException)
        {
            return null;
        }
    }

    private static async Task<int?> ProcessServeItemAsync(ServeLineReader.Item item, ServeRuntime runtime, TextWriter output, CancellationToken cancellationToken)
    {
        if (item.IsOversize)
        {
            Respond(output, ServeProtocol.Usage($"The request is longer than {ServeLineReader.MaxLineLength} characters."));
            return null;
        }

        if (string.IsNullOrWhiteSpace(item.Line))
        {
            return null;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            Write(runtime.Error, "Operation was cancelled.");
            return 130;
        }

        var response = await HandleLineAsync(item.Line, runtime, cancellationToken).ConfigureAwait(false);
        if (response is null)
        {
            Respond(output, """{"exitCode":0,"output":"bye"}""");
            return 0;
        }

        Respond(output, response);
        return null;
    }

    private static async Task<string?> HandleLineAsync(string line, ServeRuntime runtime, CancellationToken cancellationToken)
    {
        try
        {
            var request = ServeProtocol.Parse(line);
            if (request.Command is not null)
            {
                return null;
            }

            var operation = ServeProtocol.Resolve(runtime.Catalog, request.Operation!);
            ServeProtocol.ValidateInputs(operation, request.Inputs);
            var confirmation = ServeProtocol.Confirmation(request);
            return await runtime.Session.RunAsync(
                AgentSurface.Cli,
                Guid.NewGuid().ToString("N"),
                request.Credential,
                async (invocationContext, token) =>
                {
                    var invocation = await runtime.Invoker.InvokeAsync(operation, request.Inputs, token, confirmation, invocationContext).ConfigureAwait(false);
                    return ServeProtocol.Render(operation, request, invocation, runtime.Renderer);
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (AgentSurfaceConfigurationException exception)
        {
            return ServeProtocol.Usage(exception.Message);
        }
        catch (ServeStaleBuildException exception)
        {
            return ServeProtocol.Failure(1, "stale_build", exception.Message);
        }
        catch (OperationCanceledException)
        {
            return ServeProtocol.Failure(130, "cancelled", "Operation was cancelled.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return ServeProtocol.Failure(1, "operation_failed", exception.Message);
        }
    }

    private sealed class ServeLaunch
    {
        internal required string[] Args { get; init; }

        internal required Func<AgentSurfaceCliContext, OperationCatalog> Catalog { get; init; }

        internal required Func<AgentSurfaceCliContext, IServiceProvider> Services { get; init; }

        internal required AgentSurfaceCliHostOptions Options { get; init; }

        internal required AgentSurfaceCliServeOptions ServeOptions { get; init; }

        internal required ServeSnapshot? Snapshot { get; init; }

        internal required TextWriter Output { get; init; }

        internal required TextWriter Error { get; init; }

        internal LazyServiceProvider? Lazy { get; set; }
    }

    private sealed class ServeRuntime
    {
        internal required OperationCatalog Catalog { get; init; }

        internal required ServeSession Session { get; init; }

        internal required OperationInvoker Invoker { get; init; }

        internal required IAgentOutputRenderer Renderer { get; init; }

        internal required TextWriter Error { get; init; }

        internal required TimeSpan IdleTimeout { get; init; }
    }

    private static void Respond(TextWriter output, string response)
    {
        output.Write(response);
        output.Write('\n');
        output.Flush();
    }
}
