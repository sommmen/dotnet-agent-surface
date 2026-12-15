using DotNetAgentSurface.CommandLine;
using DotNetAgentSurface.Core;

namespace DotNetAgentSurface.Hosting;

/// <summary>Options for <c>AgentSurfaceCliHost.RunAsync</c>.</summary>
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

    /// <summary>
    /// Gets or sets the global credential option. When set, the flag (and its environment variable fallback) is parsed from
    /// the arguments, listed in the generated skill, and its value flows into <see cref="OperationInvocationContext.Credential"/>.
    /// </summary>
    public AgentSurfaceCliCredentialOptions? Credential { get; set; }

    /// <summary>Gets the consumer flags removed from the arguments before commands are parsed and documented in the generated skill.</summary>
    public List<AgentSurfaceCliFlag> Flags { get; } = [];

    /// <summary>
    /// Gets or sets a callback that runs after the environment guard and before the catalog or services are built, with the
    /// consumer flags parsed. Throw <see cref="AgentSurfaceConfigurationException"/> to report a usage error (exit code 2)
    /// with one line.
    /// </summary>
    public Action<AgentSurfaceCliContext>? OnFlagsParsed { get; set; }

    /// <summary>
    /// Gets or sets whether <see cref="IOperationInvocationFilter"/> services registered in the application are resolved
    /// from the lazy provider when an operation runs and wrapped around the invocation. Help, <c>generate</c>, <c>check</c> and
    /// <c>skill</c> never build the provider. Defaults to <see langword="false"/>.
    /// </summary>
    public bool ResolveFiltersFromServices { get; set; }

    /// <summary>Gets or sets the environment guard. Defaults to <see langword="null"/>: no guard.</summary>
    public AgentSurfaceCliEnvironmentGuard? Environment { get; set; }

    /// <summary>Gets the extra commands, besides help, <c>generate</c>, <c>check</c> and <c>skill</c>, that only need the catalog (see <see cref="AgentSurfaceCliHost.IsCatalogOnly"/>).</summary>
    public List<string> CatalogOnlyCommands { get; } = [];

    /// <summary>Gets additional global options listed in the generated skill, after the credential and consumer flags.</summary>
    public List<SkillGlobalOption> SkillGlobalOptions { get; } = [];

    /// <summary>Gets or sets whether the environment guard also applies to catalog-only commands. Defaults to <see langword="false"/>.</summary>
    public bool GuardCatalogOnlyCommands { get; set; }
}

/// <summary>
/// Hosts an <see cref="OperationCatalog"/> as a command-line program for an application that owns its own
/// composition root: lazy services, protected standard output, TOON by default and built-in skill generation.
/// </summary>
public static partial class AgentSurfaceCliHost
{
    /// <summary>
    /// Runs one command line and returns the process exit code. <paramref name="services"/> is invoked at most once,
    /// and only when an operation runs, so help, <c>generate</c>, <c>check</c> and <c>skill</c> commands never build
    /// the application graph. Anything else written to <see cref="Console.Out"/> during the run goes to standard
    /// error, and the original writer is restored afterwards.
    /// </summary>
    public static Task<int> RunAsync(
        string[] args,
        OperationCatalog catalog,
        Func<IServiceProvider> services,
        Action<AgentSurfaceCliHostOptions>? configure = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(services);

        return RunAsync(args, _ => catalog, _ => services(), configure, cancellationToken);
    }

    /// <summary>
    /// Runs one command line like the overload that takes a catalog, but builds the catalog and the services from the run's
    /// <see cref="AgentSurfaceCliContext"/> after the environment guard and the consumer flags have been handled. The
    /// catalog factory can use <see cref="AgentSurfaceCliContext.IsCatalogOnly"/> to build a cheap graph for commands that
    /// never invoke an operation, and the services factory runs at most once and only when an operation runs; its context carries
    /// the selected <see cref="AgentSurfaceCliContext.Operation"/>, so a host can route each operation or category to its own graph. An
    /// <see cref="AgentSurfaceConfigurationException"/> from either factory, <see cref="AgentSurfaceCliHostOptions.OnFlagsParsed"/>,
    /// the credential resolver or an operation exits with code 2 and its message on one line.
    /// </summary>
    public static async Task<int> RunAsync(
        string[] args,
        Func<AgentSurfaceCliContext, OperationCatalog> catalog,
        Func<AgentSurfaceCliContext, IServiceProvider> services,
        Action<AgentSurfaceCliHostOptions>? configure = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(services);

        var options = new AgentSurfaceCliHostOptions();
        configure?.Invoke(options);
        ValidateOptions(options);

        var originalOut = Console.Out;
        var output = options.Output ?? originalOut;
        var error = options.Error ?? Console.Error;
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

        var exitCode = 0;
        Console.SetOut(Console.Error);
        try
        {
            try
            {
                var prepared = Prepare(args ?? [], options);
                if (prepared.Refusal is not null)
                {
                    Write(error, prepared.Refusal);
                    return 1;
                }

                var context = prepared.Context!;
                options.OnFlagsParsed?.Invoke(context);
                var builtCatalog = catalog(context) ?? throw new InvalidOperationException("The catalog factory returned null.");
                OperationDescriptor? selected = null;
                lazy = new LazyServiceProvider(() => services(context with { Operation = selected }));
                var result = await ExecuteAsync(context, builtCatalog, lazy, options, operation => selected = operation, cancellation.Token).ConfigureAwait(false);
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
    /// Returns whether <paramref name="args"/> only need the operation catalog and never run an operation: no command,
    /// <c>--help</c>/<c>-h</c>, <c>generate</c>, <c>check</c>, <c>skill generate</c>, <c>skill check</c>, or a command listed in
    /// <paramref name="extraCommands"/> (for example <c>routes</c>). A host can use it to build a cheap tooling graph for
    /// those commands. Flags before the command are skipped; pass <paramref name="globalOptions"/> for host flags that take a value.
    /// </summary>
    public static bool IsCatalogOnly(string[] args, IEnumerable<string>? extraCommands = null, IReadOnlyList<CommandLineGlobalOption>? globalOptions = null)
    {
        if (args is null || args.Length == 0)
        {
            return true;
        }

        // A value consumed by a leading global flag (for example "--token -h") is not a help request, matching the adapter's dispatch.
        var start = OperationCommandLineAdapter.FindCommandStart(args, globalOptions);
        if (start >= args.Length || args[start] is "--help" or "-h")
        {
            return true;
        }

        var command = args[start..];
        return command.TakeWhile(static arg => arg != "--").Any(static arg => arg is "--help" or "-h")
            || SkillGeneratorCommand.CanHandle(command)
            || (extraCommands ?? []).Any(extra => string.Equals(extra, command[0], StringComparison.OrdinalIgnoreCase));
    }
    private static void ValidateOptions(AgentSurfaceCliHostOptions options)
    {
        if (options.Credential is { } credential && string.IsNullOrWhiteSpace(credential.Flag.TrimStart('-')))
        {
            throw new ArgumentException("The credential flag must not be empty.", nameof(options));
        }

        foreach (var flag in options.Flags)
        {
            if (string.IsNullOrWhiteSpace(flag.Name.TrimStart('-')))
            {
                throw new ArgumentException("A consumer flag needs a name.", nameof(options));
            }
        }
    }

    private sealed record Prepared(AgentSurfaceCliContext? Context, string? Refusal);

    private static Prepared Prepare(string[] args, AgentSurfaceCliHostOptions options, bool resident = false)
    {
        var (remaining, flags) = ExtractFlags(args, options.Flags);
        var catalogOnly = !resident && IsCatalogOnly(remaining, options.CatalogOnlyCommands, GlobalOptions(options));
        var environment = System.Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
            ?? System.Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
            ?? options.Environment?.DefaultEnvironment
            ?? "Production";

        if (options.Environment is { } guard)
        {
            if ((!catalogOnly || options.GuardCatalogOnlyCommands) && IsRefused(guard, environment))
            {
                var hint = guard.OverrideEnvironmentVariable is null ? "." : $" Set {guard.OverrideEnvironmentVariable}=true to override.";
                return new Prepared(null, $"Refusing to run against {environment}.{hint}");
            }

            if (guard.PinEnvironment)
            {
                System.Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", environment);
                System.Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", environment);
            }
        }

        return new Prepared(new AgentSurfaceCliContext(remaining, catalogOnly, environment, flags), null);
    }

    private static bool IsRefused(AgentSurfaceCliEnvironmentGuard guard, string environment) =>
        guard.RefusedEnvironments.Any(refused => environment.StartsWith(refused, StringComparison.OrdinalIgnoreCase))
        && (guard.OverrideEnvironmentVariable is null
            || !string.Equals(System.Environment.GetEnvironmentVariable(guard.OverrideEnvironmentVariable), "true", StringComparison.OrdinalIgnoreCase));

    private static (string[] Args, AgentSurfaceCliFlags Flags) ExtractFlags(string[] args, IReadOnlyList<AgentSurfaceCliFlag> declared)
    {
        if (declared.Count == 0)
        {
            return (args, AgentSurfaceCliFlags.Empty);
        }

        var byKey = declared.ToDictionary(static flag => flag.Key, StringComparer.Ordinal);
        var found = new Dictionary<string, string?>(StringComparer.Ordinal);
        var kept = new List<string>(args.Length);
        for (var index = 0; index < args.Length; index++)
        {
            var arg = args[index];
            if (arg == "--")
            {
                kept.AddRange(args.Skip(index));
                break;
            }

            var name = arg.StartsWith("--", StringComparison.Ordinal) ? arg[2..] : null;
            string? inline = null;
            if (name is not null && name.IndexOf('=') is var equals and >= 0)
            {
                inline = name[(equals + 1)..];
                name = name[..equals];
            }

            if (name is null || !byKey.TryGetValue(OperationNaming.ToMatchKey(name), out var flag))
            {
                kept.Add(arg);
                continue;
            }

            if (flag.ValueName is null)
            {
                found[flag.Key] = null;
            }
            else if (inline is not null)
            {
                found[flag.Key] = inline;
            }
            else if (index + 1 < args.Length)
            {
                found[flag.Key] = args[++index];
            }
            else
            {
                throw new AgentSurfaceConfigurationException($"Flag '{flag.Name}' needs a value: {flag.Name} <{flag.ValueName}>.");
            }
        }

        return ([.. kept], new AgentSurfaceCliFlags(found));
    }

    private static IReadOnlyList<CommandLineGlobalOption> GlobalOptions(AgentSurfaceCliHostOptions options) =>
        options.Credential is { } credential
            ? [new CommandLineGlobalOption(credential.Flag, ConfigKey: CredentialKey, Description: credential.Description)]
            : [];

    private const string CredentialKey = "credential";

    private static async Task<CommandLineExecutionResult> ExecuteAsync(
        AgentSurfaceCliContext context,
        OperationCatalog catalog,
        LazyServiceProvider services,
        AgentSurfaceCliHostOptions options,
        Action<OperationDescriptor> operationSelected,
        CancellationToken cancellationToken)
    {
        var args = context.Args;
        var globalOptions = GlobalOptions(options);
        if (SkillGeneratorCommand.CanHandle(args))
        {
            var name = options.SkillName ?? options.ExecutableName;
            var documented = SkillGlobalOptionList(options);
            var generation = name is null && options.SkillDescription is null && documented.Count == 0
                ? null
                : CreateGeneration(name, options);
            if (generation is not null && documented.Count > 0)
            {
                generation = generation with { GlobalOptions = documented };
            }

            return await SkillGeneratorCommand.ExecuteAsync(
                args,
                catalog,
                options.SkillOutputDirectory,
                cancellationToken,
                generation).ConfigureAwait(false);
        }

        var baseCredential = options.Credential is { } credential
            ? OperationCommandLineAdapter.ReadConfigurationValues(args, globalOptions).GetValueOrDefault(CredentialKey)
                ?? ReadCredentialEnvironment(credential)
            : null;
        if (!string.IsNullOrEmpty(baseCredential) && options.Credential?.Accessor is { } accessor)
        {
            accessor.Credential = baseCredential;
        }

        var invoker = CreateInvoker(services, options);
        var adapter = new OperationCommandLineAdapter(
            catalog,
            invoker,
            options.Renderer ?? new ToonAgentOutputRenderer(),
            invocationContext: null,
            new OperationCommandLineOptions
            {
                GlobalOptions = globalOptions,
                OperationSelected = operationSelected,
                InvocationContextResolver = options.Credential is null
                    ? null
                    : async (invocation, token) =>
                    {
                        var resolved = string.IsNullOrEmpty(baseCredential) && options.Credential.Resolver is { } resolver
                            ? await resolver(new AgentSurfaceCliCredentialContext(services, context.Flags, context.Environment), token).ConfigureAwait(false)
                            : baseCredential;
                        if (options.Credential.Accessor is { } target)
                        {
                            target.Credential = resolved;
                        }

                        return (invocation ?? new OperationInvocationContext()) with { Credential = string.IsNullOrEmpty(resolved) ? invocation?.Credential : resolved };
                    }
            });
        return await adapter.ExecuteAsync(args, cancellationToken).ConfigureAwait(false);
    }

    internal static string? ReadCredentialEnvironment(AgentSurfaceCliCredentialOptions credential) =>
        credential.EnvironmentVariable is null ? null : System.Environment.GetEnvironmentVariable(credential.EnvironmentVariable);

    private static OperationInvoker CreateInvoker(IServiceProvider services, AgentSurfaceCliHostOptions options)
    {
        var invokerOptions = new OperationInvokerOptions();
        if (options.ResolveFiltersFromServices)
        {
            invokerOptions.Filters.Add(new ServiceFilters(services));
        }

        return new OperationInvoker(
            services,
            policies: [new DangerousOperationConfirmationPolicy(), .. options.Policies],
            options: invokerOptions);
    }

    private static List<SkillGlobalOption> SkillGlobalOptionList(AgentSurfaceCliHostOptions options)
    {
        var list = new List<SkillGlobalOption>();
        if (options.Credential is { } credential)
        {
            var environment = credential.EnvironmentVariable is null ? string.Empty : $" (or set {credential.EnvironmentVariable})";
            list.Add(new SkillGlobalOption($"{Dashed(credential.Flag)} <{credential.ValueName}>", (credential.Description ?? "The credential used by operations that call a protected service.") + environment));
        }

        foreach (var flag in options.Flags)
        {
            list.Add(new SkillGlobalOption(flag.ValueName is null ? Dashed(flag.Name) : $"{Dashed(flag.Name)} <{flag.ValueName}>", flag.Description ?? "A host-specific flag."));
        }

        list.AddRange(options.SkillGlobalOptions);
        return list;
    }

    private static string Dashed(string flag) => flag.StartsWith("--", StringComparison.Ordinal) ? flag : "--" + flag.TrimStart('-');

    private sealed class ServiceFilters(IServiceProvider services) : IOperationInvocationFilter
    {
        private static readonly object ItemsKey = new();

        // Not async on purpose: filters such as the CAP publisher set an AsyncLocal scope synchronously, and it must stay set in the invoker's execution context.
        public ValueTask OnInvokingAsync(OperationInvocationFilterContext context)
        {
            var filters = (context.InvocationContext.Services ?? services).GetService(typeof(IEnumerable<IOperationInvocationFilter>)) is IEnumerable<IOperationInvocationFilter> resolved
                ? resolved.ToArray()
                : [];
            context.Items[ItemsKey] = filters;
            for (var index = 0; index < filters.Length; index++)
            {
                var pending = filters[index].OnInvokingAsync(context);
                if (!pending.IsCompletedSuccessfully)
                {
                    return EnterRemainingAsync(pending, filters, index + 1, context);
                }
            }

            return default;
        }

        private static async ValueTask EnterRemainingAsync(ValueTask pending, IOperationInvocationFilter[] filters, int next, OperationInvocationFilterContext context)
        {
            await pending.ConfigureAwait(false);
            for (var index = next; index < filters.Length; index++)
            {
                await filters[index].OnInvokingAsync(context).ConfigureAwait(false);
            }
        }
        public async ValueTask<OperationInvocationResult> OnInvokedAsync(OperationInvocationFilterContext context, OperationInvocationResult result)
        {
            foreach (var filter in Resolved(context).Reverse())
            {
                result = await filter.OnInvokedAsync(context, result).ConfigureAwait(false);
            }

            return result;
        }

        public async ValueTask OnExceptionAsync(OperationInvocationFilterContext context, Exception exception)
        {
            foreach (var filter in Resolved(context))
            {
                await filter.OnExceptionAsync(context, exception).ConfigureAwait(false);
            }
        }

        private static IOperationInvocationFilter[] Resolved(OperationInvocationFilterContext context) =>
            context.Items.TryGetValue(ItemsKey, out var value) && value is IOperationInvocationFilter[] filters ? filters : [];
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





