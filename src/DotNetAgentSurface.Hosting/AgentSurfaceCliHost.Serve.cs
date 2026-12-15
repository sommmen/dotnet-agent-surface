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
        serveOptions ??= new AgentSurfaceCliServeOptions();
        if (!Enum.IsDefined(serveOptions.Protocol))
        {
            throw new ArgumentOutOfRangeException(nameof(serveOptions), serveOptions.Protocol, "Unknown serve protocol.");
        }

        var mcp = serveOptions.Protocol == AgentSurfaceCliServeProtocol.McpStdio;
        var originalOut = Console.Out;
        var output = serveOptions.Output ?? options.Output ?? originalOut;
        var error = options.Error ?? Console.Error;
        var input = mcp ? null : serveOptions.Input ?? new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        var mcpInput = mcp ? serveOptions.InputStream ?? Console.OpenStandardInput() : null;
        var mcpOutput = mcp ? serveOptions.OutputStream ?? Console.OpenStandardOutput() : null;

        ServeSnapshot? snapshot = null;
        if (serveOptions.RequireSnapshot)
        {
            var entryFileName = serveOptions.EntryFileNameOverride ?? Path.GetFileName(System.Reflection.Assembly.GetEntryAssembly()?.Location ?? string.Empty);
            var gate = ServeSnapshot.Gate(serveOptions.SnapshotDirectoryOverride ?? AppContext.BaseDirectory, entryFileName);
            if (!gate.Ok)
            {
                Write(error, gate.Message!);
                return 2;
            }

            snapshot = gate.Snapshot;
        }

        LazyServiceProvider? lazy = null;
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

        int exitCode;
        Console.SetOut(Console.Error);
        try
        {
            try
            {
                var prepared = Prepare(args ?? [], options, resident: true);
                if (prepared.Refusal is not null)
                {
                    Write(error, prepared.Refusal);
                    return 1;
                }

                var context = prepared.Context!;
                RejectStartupCredential(context.Args, options);
                options.OnFlagsParsed?.Invoke(context);
                var fullCatalog = catalog(context) ?? throw new InvalidOperationException("The catalog factory returned null.");
                lazy = new LazyServiceProvider(() => services(context));
                var invoker = CreateInvoker(lazy, options);
                var session = new ServeSession(context, options, lazy, invoker, snapshot);
                exitCode = mcp
                    ? await ServeMcpAsync(fullCatalog.ForSurface(AgentSurface.Mcp), invoker, session, mcpInput!, mcpOutput!, error, serveOptions.IdleTimeout, cancellation.Token).ConfigureAwait(false)
                    : await ServeJsonLinesAsync(fullCatalog.ForSurface(AgentSurface.Cli), session, invoker, options.Renderer ?? new ToonAgentOutputRenderer(), input!, output, error, serveOptions.IdleTimeout, cancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Write(error, "Operation was cancelled.");
                exitCode = 130;
            }
            catch (AgentSurfaceConfigurationException exception)
            {
                Write(error, exception.Message);
                exitCode = 2;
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

            if (options.DisposeServices && lazy is not null)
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

    private static async Task<int> ServeJsonLinesAsync(
        OperationCatalog catalog,
        ServeSession session,
        OperationInvoker invoker,
        IAgentOutputRenderer renderer,
        TextReader input,
        TextWriter output,
        TextWriter error,
        TimeSpan idleTimeout,
        CancellationToken cancellationToken)
    {
        using var reader = new ServeLineReader(input);
        while (true)
        {
            ServeLineReader.Item item;
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                idle.CancelAfter(idleTimeout);
                try
                {
                    item = await reader.ReadAsync(idle.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    Write(error, $"Idle for {idleTimeout}; stopping.");
                    return 0;
                }
                catch (System.Threading.Channels.ChannelClosedException)
                {
                    return 0;
                }
            }

            if (item.IsOversize)
            {
                Respond(output, ServeProtocol.Usage($"The request is longer than {ServeLineReader.MaxLineLength} characters."));
                continue;
            }

            if (item.Line is null)
            {
                return 0;
            }

            if (string.IsNullOrWhiteSpace(item.Line))
            {
                continue;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                Write(error, "Operation was cancelled.");
                return 130;
            }

            var response = await HandleLineAsync(item.Line, catalog, session, invoker, renderer, cancellationToken).ConfigureAwait(false);
            if (response is null)
            {
                Respond(output, """{"exitCode":0,"output":"bye"}""");
                return 0;
            }

            Respond(output, response);
        }
    }

    private static async Task<string?> HandleLineAsync(
        string line,
        OperationCatalog catalog,
        ServeSession session,
        OperationInvoker invoker,
        IAgentOutputRenderer renderer,
        CancellationToken cancellationToken)
    {
        try
        {
            var request = ServeProtocol.Parse(line);
            if (request.Command is not null)
            {
                return null;
            }

            var operation = ServeProtocol.Resolve(catalog, request.Operation!);
            ServeProtocol.ValidateInputs(operation, request.Inputs);
            var confirmation = ServeProtocol.Confirmation(request);
            return await session.RunAsync(
                AgentSurface.Cli,
                Guid.NewGuid().ToString("N"),
                request.Credential,
                async (invocationContext, token) =>
                {
                    var invocation = await invoker.InvokeAsync(operation, request.Inputs, token, confirmation, invocationContext).ConfigureAwait(false);
                    return ServeProtocol.Render(operation, request, invocation, renderer);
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

    private static void Respond(TextWriter output, string response)
    {
        output.Write(response);
        output.Write('\n');
        output.Flush();
    }
}
