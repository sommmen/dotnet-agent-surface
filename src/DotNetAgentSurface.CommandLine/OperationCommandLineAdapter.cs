using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DotNetAgentSurface.Core;

namespace DotNetAgentSurface.CommandLine;

/// <summary>
/// Routes command-line invocations to operations in an <see cref="OperationCatalog"/>, honoring each
/// operation's <see cref="OperationDescriptor.Category"/> as a nested command group.
/// </summary>
/// <remarks>
/// <para>
/// <b>Category-path convention:</b> a <see cref="OperationDescriptor.Category"/> is a whitespace-separated path
/// of command-group segments (see <see cref="OperationCatalog.GetCategorySegments"/>). For example, an operation
/// with <c>Category = "customers"</c> and <c>Name = "find-customer"</c> is invoked as
/// <c>myapp-cli customers find-customer --email ...</c>; an operation with <c>Category = "projects archived"</c>
/// is invoked as <c>myapp-cli projects archived &lt;name&gt;</c> (two nested command groups). Operations with a
/// null or blank category remain at the command-line root, e.g. <c>myapp-cli find-customer ...</c>. Category and
/// operation-name/alias matching is case-insensitive and treats <c>_</c> and <c>-</c> alike for operation names
/// (<c>run-query</c> invokes <c>run_query</c>); help output is sorted using ordinal string comparison and shows
/// the kebab-case form.
/// </para>
/// <para>
/// <b>Arguments:</b> operation inputs are flags after the operation name: <c>--name value</c>, <c>--name=value</c>,
/// bare boolean switches (<c>--verbose</c>) and <c>--no-verbose</c>, repeated flags for array parameters, kebab-case
/// aliases (<c>--context-name</c>), <c>@path</c> to read a value from a file (<c>@@</c> escapes a literal leading
/// <c>@</c>), and <c>-</c> to read a value from standard input. Text is parsed as JSON only for parameters that are
/// not string-like; <c>string</c>, <c>char</c>, <c>Guid</c> and enum parameters receive the text verbatim.
/// </para>
/// <para>
/// <b>Global flags</b> (<c>--output</c>/<c>--format</c>, <c>--fields</c>, <c>--full</c>, <c>--headers</c>, <c>--confirm</c>,
/// <c>--yes</c>, and host-declared <see cref="CommandLineGlobalOption"/>s) are recognized before the operation
/// name, and after it only when the operation does not declare a parameter with that name.
/// </para>
/// <para>
/// <b>Output:</b> a <see cref="string"/> result is written verbatim: never JSON-quoted, projected, or truncated.
/// Projection, <c>--fields</c> and <c>--full</c> apply to object results only.
/// </para>
/// </remarks>
public sealed class OperationCommandLineAdapter
{
    private const int MaxTypeNameDepth = 8;

    private static readonly string[] OutputKeys = ["output", "format"];

    private readonly OperationCatalog _catalog;
    private readonly OperationInvoker _invoker;
    private readonly CommandNode _root;
    private readonly IAgentOutputRenderer _defaultRenderer;
    private readonly bool _useAxiOutputContract;
    private readonly OperationInvocationContext? _invocationContext;
    private readonly OperationCommandLineOptions _options;
    private readonly Dictionary<string, CommandLineGlobalOption> _hostOptions;

    /// <summary>
    /// Creates a command-line adapter. Supplying a renderer enables the AXI output contract and makes that renderer
    /// the default format; omitting it preserves the historical JSON-only output for existing hosts.
    /// </summary>
    public OperationCommandLineAdapter(
        OperationCatalog catalog,
        OperationInvoker invoker,
        IAgentOutputRenderer? defaultRenderer = null,
        OperationInvocationContext? invocationContext = null,
        OperationCommandLineOptions? options = null)
    {
        if (catalog is null)
        {
            throw new ArgumentNullException(nameof(catalog));
        }

        _catalog = catalog.ForSurface(AgentSurface.Cli);
        _invoker = invoker ?? throw new ArgumentNullException(nameof(invoker));
        _defaultRenderer = defaultRenderer ?? new JsonAgentOutputRenderer();
        _useAxiOutputContract = defaultRenderer is not null;
        _invocationContext = invocationContext;
        _options = options ?? new OperationCommandLineOptions();
        _hostOptions = new Dictionary<string, CommandLineGlobalOption>(StringComparer.Ordinal);
        foreach (var option in _options.GlobalOptions)
        {
            _hostOptions[OperationNaming.ToMatchKey(option.FlagName)] = option;
        }

        _root = BuildCommandTree(_catalog.Operations);
    }

    /// <summary>Executes one command line. Never throws for usage, operation, input, rendering, or cancellation failures; they map to exit codes 2, 1, 1 and 130.</summary>
    public async ValueTask<CommandLineExecutionResult> ExecuteAsync(
        string[] args,
        CancellationToken cancellationToken = default,
        OperationInvocationContext? invocationContext = null)
    {
        args ??= [];

        try
        {
            return await ExecuteCommandAsync(args, cancellationToken, invocationContext).ConfigureAwait(false);
        }
        catch (CommandLineUsageException exception)
        {
            return CommandLineExecutionResult.Failure(exception.Message, 2);
        }
        catch (AgentSurfaceConfigurationException exception)
        {
            return CommandLineExecutionResult.Failure(exception.Message, 2);
        }
        catch (OperationCanceledException)
        {
            return CommandLineExecutionResult.Failure("Operation was cancelled.", 130);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Standard input failures and exceptions from a custom renderer must not escape the adapter.
            return CommandLineExecutionResult.Failure(exception.Message);
        }
    }

    /// <summary>
    /// Returns the index of the first argument that is not a leading global flag (or a global flag's value), so a host can
    /// recognize its own verbs (<c>skill</c>, <c>session</c>) after flags such as <c>--connection x</c>. A help flag
    /// stops the scan and its index is returned.
    /// </summary>
    public static int FindCommandStart(string[] args, IReadOnlyList<CommandLineGlobalOption>? globalOptions = null)
    {
        if (args is null)
        {
            return 0;
        }

        var hostKeys = new HashSet<string>(
            (globalOptions ?? []).Select(static option => OperationNaming.ToMatchKey(option.FlagName)),
            StringComparer.Ordinal);
        var index = 0;
        while (index < args.Length && args[index] is not ("--help" or "-h") && TrySplitFlag(args[index], out var name, out var inline))
        {
            var key = OperationNaming.ToMatchKey(name);
            if (inline is null && (IsValueTakingBuiltin(key) || hostKeys.Contains(key)))
            {
                index++;
            }

            index++;
        }

        return Math.Min(index, args.Length);
    }

    /// <summary>
    /// Removes the global flags (and their values) from <paramref name="args"/> and returns what is left, so a host verb
    /// such as <c>session</c> or <c>skill</c> accepts <c>--session x</c> or <c>--format json</c> after the verb as well as
    /// before it. Recognizes the adapter's own flags and <paramref name="globalOptions"/>; <paramref name="exceptFlags"/>
    /// names flags (without dashes) that must be left in place because the verb uses them itself. A value-taking flag
    /// without a value is left in place so the verb rejects it. Everything else, including unknown flags, is kept.
    /// </summary>
    public static string[] RemoveGlobalFlags(string[]? args, IReadOnlyList<CommandLineGlobalOption>? globalOptions = null, IEnumerable<string>? exceptFlags = null)
    {
        if (args is null)
        {
            return [];
        }

        var hostKeys = new HashSet<string>(
            (globalOptions ?? []).Select(static option => OperationNaming.ToMatchKey(option.FlagName)),
            StringComparer.Ordinal);
        var excluded = new HashSet<string>((exceptFlags ?? []).Select(OperationNaming.ToMatchKey), StringComparer.Ordinal);
        var kept = new List<string>(args.Length);
        for (var index = 0; index < args.Length; index++)
        {
            if (!TrySplitFlag(args[index], out var name, out var inline))
            {
                kept.Add(args[index]);
                continue;
            }

            var key = OperationNaming.ToMatchKey(name);
            if (excluded.Contains(key) || !(IsValueTakingBuiltin(key) || IsBooleanBuiltin(key) || hostKeys.Contains(key)))
            {
                kept.Add(args[index]);
                continue;
            }

            if (inline is not null || IsBooleanBuiltin(key))
            {
                continue;
            }

            if (index + 1 < args.Length && !(args[index + 1].StartsWith("--", StringComparison.Ordinal) && args[index + 1].Length > 2))
            {
                index++;
            }
            else
            {
                kept.Add(args[index]);
            }
        }

        return [.. kept];
    }

    /// <summary>
    /// Describes the global flags for a host verb's help: the adapter's own flags (without <paramref name="exceptFlags"/>)
    /// followed by <paramref name="globalOptions"/>.
    /// </summary>
    public static string RenderGlobalFlagHelp(IReadOnlyList<CommandLineGlobalOption>? globalOptions = null, IEnumerable<string>? exceptFlags = null)
    {
        var excluded = new HashSet<string>((exceptFlags ?? []).Select(OperationNaming.ToMatchKey), StringComparer.Ordinal);
        var lines = new List<string> { "Global flags (accepted before or after the command):" };
        if (!excluded.Contains("output"))
        {
            lines.Add("  --output <toon|json> (alias: --format)");
        }
        else if (!excluded.Contains("format"))
        {
            lines.Add("  --format <toon|json>");
        }

        lines.Add("  --fields <name,...>");
        lines.Add("  --full");
        lines.Add("  --headers");
        lines.Add("  --confirm");
        lines.Add("  --yes");
        lines.AddRange((globalOptions ?? []).Select(static option =>
            $"  --{option.FlagName} <value>{(string.IsNullOrWhiteSpace(option.Description) ? string.Empty : " - " + option.Description)}"));
        return string.Join("\n", lines);
    }
    /// <summary>
    /// Reads the values of <paramref name="globalOptions"/> that declare a <see cref="CommandLineGlobalOption.ConfigKey"/>
    /// from <paramref name="args"/>, so a host can apply them to its configuration before building. The catalog does
    /// not exist yet at that point, so the flags are recognized anywhere in the arguments; avoid naming a configuration
    /// flag the same as an operation parameter.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ReadConfigurationValues(string[] args, IReadOnlyList<CommandLineGlobalOption> globalOptions)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (args is null || globalOptions is null || globalOptions.Count == 0)
        {
            return values;
        }

        var byKey = globalOptions.ToDictionary(option => OperationNaming.ToMatchKey(option.FlagName), StringComparer.Ordinal);
        for (var index = 0; index < args.Length; index++)
        {
            if (!TrySplitFlag(args[index], out var name, out var inline))
            {
                continue;
            }

            var key = OperationNaming.ToMatchKey(name);
            if (byKey.TryGetValue(key, out var option))
            {
                string? value = inline;
                if (value is null && index + 1 < args.Length)
                {
                    value = args[++index];
                }

                if (value is not null && option.ConfigKey is not null)
                {
                    values[option.ConfigKey] = value;
                }
            }
            else if (inline is null && IsValueTakingBuiltin(key))
            {
                index++;
            }
        }

        return values;
    }

    /// <summary>
    /// Reads the output format (<c>json</c> or <c>toon</c>) requested with <c>--output</c>/<c>--format</c> from
    /// <paramref name="args"/>, so a host can apply it to its configuration before building. The catalog does not exist yet at
    /// that point, so the flag is recognized anywhere in the arguments; values other than <c>json</c> and <c>toon</c> (for
    /// example an operation parameter named <c>output</c>) are ignored, and so are the host verbs <c>skill</c> and
    /// <c>session</c>, which use <c>--output</c> themselves. Returns <see langword="null"/> when no format was requested.
    /// </summary>
    public static string? ReadOutputFormat(string[] args, IReadOnlyList<CommandLineGlobalOption>? globalOptions = null)
    {
        if (args is null || args.Length == 0)
        {
            return null;
        }

        var commandStart = FindCommandStart(args, globalOptions);
        if (commandStart < args.Length && args[commandStart] is "skill" or "session")
        {
            return null;
        }

        var hostKeys = new HashSet<string>(
            (globalOptions ?? []).Select(static option => OperationNaming.ToMatchKey(option.FlagName)),
            StringComparer.Ordinal);
        for (var index = 0; index < args.Length; index++)
        {
            if (!TrySplitFlag(args[index], out var name, out var inline))
            {
                continue;
            }

            var key = OperationNaming.ToMatchKey(name);
            if (OutputKeys.Contains(key))
            {
                var value = inline ?? (index + 1 < args.Length ? args[index + 1] : null);
                if (value is not null && value.ToLowerInvariant() is "json" or "toon")
                {
                    return value.ToLowerInvariant();
                }
            }

            if (inline is null && (IsValueTakingBuiltin(key) || hostKeys.Contains(key)))
            {
                index++;
            }
        }

        return null;
    }

    private async ValueTask<CommandLineExecutionResult> ExecuteCommandAsync(
        string[] args,
        CancellationToken cancellationToken,
        OperationInvocationContext? invocationContext)
    {
        var state = new GlobalState();
        var node = _root;
        var index = 0;
        var pathSegments = new List<string>();

        while (index < args.Length && args[index] is not ("--help" or "-h"))
        {
            var token = args[index];

            if (TrySplitFlag(token, out var flagName, out var inlineValue))
            {
                if (!TryApplyGlobal(flagName, inlineValue, args, ref index, state))
                {
                    throw new CommandLineUsageException(
                        $"Unknown flag '{FlagOnly(token)}'. Flags before the operation name must be global flags; operation flags go after the operation name.\n\n{RenderGlobalFlags()}");
                }

                index++;
                continue;
            }

            if (node.Operations.TryGetValue(token, out var operation))
            {
                index++;
                return await ExecuteOperationAsync(operation, args, index, cancellationToken, state, invocationContext).ConfigureAwait(false);
            }

            if (node.Categories.TryGetValue(token, out var child))
            {
                node = child;
                pathSegments.Add(token);
                index++;
                continue;
            }

            return CommandLineExecutionResult.Failure(RenderUnknownOperation(token, node, pathSegments), 2);
        }

        return CommandLineExecutionResult.Success(RenderNodeHelp(node, pathSegments));
    }

    private async ValueTask<CommandLineExecutionResult> ExecuteOperationAsync(
        OperationDescriptor operation,
        string[] args,
        int startIndex,
        CancellationToken cancellationToken,
        GlobalState state,
        OperationInvocationContext? invocationContext)
    {
        var remaining = args.Skip(startIndex).ToArray();
        _options.OperationSelected?.Invoke(operation);

        if (remaining.TakeWhile(static arg => arg != "--").Any(static arg => arg is "--help" or "-h"))
        {
            return CommandLineExecutionResult.Success(RenderOperationHelp(operation));
        }

        var inputs = ParseInputs(operation, remaining, state);
        InjectGlobalValues(operation, inputs, state);
        EnsureRequiredInputs(operation, inputs);
        if (ReturnsText(operation.DeclaredReturnType) && UnsupportedTextProjection(state) is { } unsupported)
        {
            return CommandLineExecutionResult.Failure(unsupported, 2);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var confirmation = state.Confirm && state.Yes
            ? OperationConfirmation.DangerousConfirmed
            : state.Confirm
                ? OperationConfirmation.Confirmed
                : OperationConfirmation.None;
        var context = invocationContext ?? _invocationContext;
        if (_options.InvocationContextResolver is { } resolveContext)
        {
            context = await resolveContext(context, cancellationToken).ConfigureAwait(false);
        }

        var invocation = await _invoker.InvokeAsync(
            operation,
            inputs,
            cancellationToken,
            confirmation,
            WithSurface(context, state.OutputFormat, state.Headers)).ConfigureAwait(false);

        if (!invocation.Succeeded)
        {
            var error = invocation.ErrorIsVerbatim && !string.IsNullOrWhiteSpace(invocation.Error)
                ? invocation.Error!
                : FormatOperationError(invocation.IsConfirmationRequired
                    ? $"{invocation.Error} {ConfirmationHint(operation, state)}"
                    : invocation.Error);
            var failureOutput = RendersSideEffects(invocation, state) ? RenderSideEffects(invocation.SideEffects, state) : string.Empty;
            return new CommandLineExecutionResult(invocation.IsCancelled ? 130 : invocation.IsUsageError ? 2 : 1, failureOutput, error);
        }

        if (operation.IsIdempotent && invocation.Value is OperationNoOp noOp)
        {
            return CommandLineExecutionResult.Success(AppendSideEffects(noOp.Message, invocation, state));
        }

        if (invocation.Value is string text)
        {
            if (UnsupportedTextProjection(state) is { } unsupportedText)
            {
                return CommandLineExecutionResult.Failure(unsupportedText, 2);
            }

            return CommandLineExecutionResult.Success(AppendSideEffects(text, invocation, state)) with { IsVerbatimOutput = true };
        }

        var explicitFormat = state.Renderer is not null || state.Fields is not null || state.Full;
        if (!explicitFormat && invocation.Value is not null && _options.ResultRenderer?.Invoke(operation, invocation.Value) is { } rendered)
        {
            return CommandLineExecutionResult.Success(AppendSideEffects(rendered, invocation, state));
        }

        if (!_useAxiOutputContract && !explicitFormat)
        {
            // Legacy behavior: no renderer or AXI-specific output option was configured for this adapter instance,
            // so preserve the original raw-JSON output exactly for backward compatibility.
            return CommandLineExecutionResult.Success(JsonSerializer.Serialize(invocation.Value));
        }

        JsonNode? projection;
        try
        {
            projection = AgentOutputProjector.Project(invocation.Value, state.Fields, state.Full);
        }
        catch (CommandLineUsageException exception) when (RendersSideEffects(invocation, state))
        {
            return new CommandLineExecutionResult(2, RenderSideEffects(invocation.SideEffects, state), exception.Message);
        }

        if (invocation.SideEffects.Count > 0)
        {
            projection = MergeSideEffects(projection, invocation.SideEffects);
        }

        var renderer = state.Renderer ?? _defaultRenderer;
        return CommandLineExecutionResult.Success(renderer.Render(projection));
    }

    private bool RendersSideEffects(OperationInvocationResult invocation, GlobalState state) =>
        invocation.SideEffects.Count > 0
        && (_useAxiOutputContract || state.Renderer is not null || state.Fields is not null || state.Full);

    private string AppendSideEffects(string output, OperationInvocationResult invocation, GlobalState state) =>
        RendersSideEffects(invocation, state)
            ? output + "\n\n" + RenderSideEffects(invocation.SideEffects, state)
            : output;

    private string RenderSideEffects(IReadOnlyDictionary<string, object?> sideEffects, GlobalState state) =>
        (state.Renderer ?? _defaultRenderer).Render(ProjectSideEffects(sideEffects));

    private static JsonObject ProjectSideEffects(IReadOnlyDictionary<string, object?> sideEffects) =>
        AgentOutputProjector.Project(sideEffects, null, includeFullValues: true) as JsonObject ?? new JsonObject();

    private static JsonNode MergeSideEffects(JsonNode? projection, IReadOnlyDictionary<string, object?> sideEffects)
    {
        JsonObject target;
        if (projection is JsonObject root && !sideEffects.Keys.Any(root.ContainsKey))
        {
            target = root;
        }
        else
        {
            var wrapperKey = "result";
            while (sideEffects.ContainsKey(wrapperKey))
            {
                wrapperKey = "_" + wrapperKey;
            }

            target = new JsonObject { [wrapperKey] = projection };
        }

        var block = ProjectSideEffects(sideEffects);
        foreach (var key in block.Select(static property => property.Key).ToArray())
        {
            var node = block[key];
            block.Remove(key);
            target[key] = node;
        }

        return target;
    }

    private static string ConfirmationHint(OperationDescriptor operation, GlobalState state) =>
        operation.SafetyLevel != AgentSafetyLevel.Dangerous
            ? "Pass --confirm."
            : state.Confirm
                ? "--yes is also required: pass --confirm --yes."
                : "It is dangerous: pass --confirm --yes.";

    private static OperationInvocationContext WithSurface(OperationInvocationContext? context, string? outputFormat, bool includeResponseHeaders) =>
        context is null
            ? new OperationInvocationContext { Surface = AgentSurface.Cli, OutputFormat = outputFormat, IncludeResponseHeaders = includeResponseHeaders }
            : context with { Surface = AgentSurface.Cli, OutputFormat = outputFormat ?? context.OutputFormat, IncludeResponseHeaders = includeResponseHeaders || context.IncludeResponseHeaders };

    private static string? UnsupportedTextProjection(GlobalState state)
    {
        var flag = state.Fields is not null ? "--fields" : state.Full ? "--full" : null;
        return flag is null
            ? null
            : $"{flag} is not supported for this operation's text output: it returns a pre-rendered string, which is written verbatim. Field selection cannot be applied to text output, whatever --output format is requested; drop {flag}.";
    }

    private static bool ReturnsText(Type returnType)
    {
        if (returnType.IsGenericType)
        {
            var definition = returnType.GetGenericTypeDefinition().FullName;
            if (definition is "System.Threading.Tasks.Task`1" or "System.Threading.Tasks.ValueTask`1")
            {
                return returnType.GetGenericArguments()[0] == typeof(string);
            }
        }

        return returnType == typeof(string);
    }

    private static void EnsureRequiredInputs(OperationDescriptor operation, Dictionary<string, JsonElement> inputs)
    {
        var missing = operation.Parameters
            .Where(parameter => parameter.IsRequired && !inputs.ContainsKey(parameter.Name))
            .Select(static parameter => "--" + OperationNaming.ToKebabCase(parameter.Name))
            .ToArray();
        if (missing.Length > 0)
        {
            throw new CommandLineUsageException($"missing required {string.Join(", ", missing)}. Run the operation with --help for usage.");
        }
    }

    private string FormatOperationError(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return "Operation failed. Check the supplied inputs and try again.";
        }

        var message = error!.TrimEnd();
        return _options.FlattenOperationErrors
            ? message.Replace("\r", " ").Replace("\n", " ").Trim()
            : message;
    }

    private static bool TrySplitFlag(string token, out string name, out string? inlineValue)
    {
        name = string.Empty;
        inlineValue = null;
        if (token.Length < 2 || token[0] != '-')
        {
            return false;
        }

        var body = token.StartsWith("--", StringComparison.Ordinal) ? token.Substring(2) : token.Substring(1);
        var equals = body.IndexOf('=');
        if (equals >= 0)
        {
            name = body.Substring(0, equals);
            inlineValue = body.Substring(equals + 1);
        }
        else
        {
            name = body;
        }

        return name.Length > 0;
    }

    private static readonly char[] FieldSeparators = [',', ' ', '\t'];
    private static readonly Regex FieldListToken = new(@"^[A-Za-z_][\w.]*(,[A-Za-z_][\w.]*)*$", RegexOptions.CultureInvariant);

    private static bool IsValueTakingBuiltin(string key) => key is "output" or "format" or "fields";

    private static bool IsBooleanBuiltin(string key) => key is "full" or "headers" or "confirm" or "yes";

    /// <summary>
    /// Applies a global flag; <paramref name="index"/> is advanced past a consumed value. Returns false when the flag is not global.
    /// With <paramref name="consumeFieldTokens"/>, <c>--fields</c> also takes the following field-list-looking tokens (an unquoted PowerShell list).
    /// </summary>
    private bool TryApplyGlobal(string name, string? inlineValue, string[] args, ref int index, GlobalState state, bool consumeFieldTokens = false)
    {
        var key = OperationNaming.ToMatchKey(name);
        var display = "--" + name;

        if (OutputKeys.Contains(key))
        {
            var value = RequireValue(display, inlineValue, args, ref index);
            if (state.Renderer is not null)
            {
                throw new CommandLineUsageException("Specify --output at most once.");
            }

            var format = value.ToLowerInvariant();
            state.Renderer = format switch
            {
                "toon" => new ToonAgentOutputRenderer(),
                "json" => new JsonAgentOutputRenderer(),
                _ => throw new CommandLineUsageException($"Unknown --output value. Expected 'toon' or 'json'."),
            };
            state.OutputFormat = format;
            return true;
        }

        if (key == "fields")
        {
            var value = RequireValue(display, inlineValue, args, ref index);
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new CommandLineUsageException("The --fields flag requires a comma-separated list of field names.");
            }

            var values = new List<string> { value };
            while (consumeFieldTokens && inlineValue is null && index + 1 < args.Length && FieldListToken.IsMatch(args[index + 1]))
            {
                values.Add(args[++index]);
            }

            var fields = values
                .SelectMany(static text => text.Split(FieldSeparators, StringSplitOptions.RemoveEmptyEntries))
                .Select(static field => field.Trim())
                .Where(static field => field.Length > 0)
                .ToArray();
            if (fields.Length == 0)
            {
                throw new CommandLineUsageException("The --fields flag requires at least one field name.");
            }

            state.Fields = [.. (state.Fields ?? []).Concat(fields).Distinct(StringComparer.Ordinal)];
            return true;
        }

        if (IsBooleanBuiltin(key))
        {
            var enabled = inlineValue is null || ParseSwitch(display, inlineValue);
            switch (key)
            {
                case "full":
                    state.Full = ClaimSwitch(display, state.Full, enabled);
                    break;
                case "headers":
                    state.Headers = ClaimSwitch(display, state.Headers, enabled);
                    break;
                case "confirm":
                    state.Confirm = ClaimSwitch(display, state.Confirm, enabled);
                    break;
                default:
                    state.Yes = ClaimSwitch(display, state.Yes, enabled);
                    break;
            }

            return true;
        }

        if (_hostOptions.TryGetValue(key, out var host))
        {
            state.HostValues[host.InjectAs ?? host.FlagName] = RequireValue(display, inlineValue, args, ref index);
            return true;
        }

        return false;
    }

    // Option values can carry secrets, so usage errors name the flag but never echo its inline value.
    private static string FlagOnly(string token)
    {
        var separator = token.IndexOf('=');
        return separator < 0 ? token : token.Substring(0, separator);
    }

    private static bool ClaimSwitch(string display, bool alreadySet, bool enabled) =>
        alreadySet ? throw new CommandLineUsageException($"Specify {display} at most once.") : enabled;

    private static bool ParseSwitch(string display, string value) =>
        bool.TryParse(value, out var parsed)
            ? parsed
            : throw new CommandLineUsageException($"Invalid value for {display}. Expected 'true' or 'false'.");

    private static string RequireValue(string display, string? inlineValue, string[] args, ref int index)
    {
        if (inlineValue is not null)
        {
            return inlineValue;
        }

        if (index + 1 >= args.Length || (args[index + 1].StartsWith("--", StringComparison.Ordinal) && args[index + 1].Length > 2))
        {
            throw new CommandLineUsageException($"The {display} flag requires a value. Use '{display} <value>' or '{display}=<value>'.");
        }

        return args[++index];
    }

    private Dictionary<string, JsonElement> ParseInputs(OperationDescriptor operation, string[] arguments, GlobalState state)
    {
        var parameters = operation.Parameters.Where(static parameter => !parameter.IsAmbient).ToArray();
        var byKey = IndexByMatchKey(parameters);
        var groups = ExpansionGroups(parameters, byKey);
        var groupJson = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var inputs = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        var collections = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var stdinConsumed = false;
        var positionals = parameters.Where(static parameter => parameter.Position is not null).OrderBy(static parameter => parameter.Position).ToArray();
        var positionalsSupplied = 0;
        var positionalNames = new HashSet<string>(StringComparer.Ordinal);
        var flagsEnded = false;

        for (var index = 0; index < arguments.Length; index++)
        {
            var token = arguments[index];
            if (!flagsEnded && token == "--" && positionals.Length > 0)
            {
                flagsEnded = true;
                continue;
            }

            if (flagsEnded || !TrySplitFlag(token, out var name, out var inlineValue))
            {
                if (positionals.Length == 0)
                {
                    throw new CommandLineUsageException($"Unexpected positional argument at position {index + 1}. Supply inputs as flags: --name value or --name=value.");
                }

                var target = positionalsSupplied < positionals.Length
                    ? positionals[positionalsSupplied]
                    : positionals[^1] is { } last && CommandLineValueConverter.TryGetCollectionElementType(last.ParameterType, out _) ? last : null;
                if (target is null)
                {
                    throw new CommandLineUsageException($"Unexpected positional argument '{token}'. Usage: {RenderUsage(operation)}");
                }

                positionalsSupplied++;
                var isCollection = CommandLineValueConverter.TryGetCollectionElementType(target.ParameterType, out _);
                if (!isCollection && inputs.ContainsKey(target.Name))
                {
                    throw new CommandLineUsageException(DuplicateInputMessage(target));
                }

                positionalNames.Add(target.Name);
                var positionalValue = ResolveValue(token, ref stdinConsumed);
                if (isCollection)
                {
                    if (!collections.TryGetValue(target.Name, out var items))
                    {
                        collections[target.Name] = items = [];
                    }

                    items.Add(positionalValue);
                }
                else
                {
                    inputs[target.Name] = CommandLineValueConverter.ToJson(target.ParameterType, positionalValue);
                }

                continue;
            }

            var key = OperationNaming.ToMatchKey(name);
            var isLong = token.StartsWith("--", StringComparison.Ordinal);

            if (isLong && byKey.TryGetValue(key, out var parameter))
            {
                if (positionalNames.Contains(parameter.Name) && !CommandLineValueConverter.TryGetCollectionElementType(parameter.ParameterType, out _))
                {
                    throw new CommandLineUsageException(DuplicateInputMessage(parameter));
                }

                if (CommandLineValueConverter.IsBoolean(parameter.ParameterType))
                {
                    inputs[parameter.Name] = ReadBooleanSwitch(token, inlineValue, arguments, ref index);
                    continue;
                }

                var value = ResolveValue(RequireValue("--" + name, inlineValue, arguments, ref index), ref stdinConsumed);
                if (CommandLineValueConverter.TryGetCollectionElementType(parameter.ParameterType, out _))
                {
                    if (!collections.TryGetValue(parameter.Name, out var list))
                    {
                        collections[parameter.Name] = list = [];
                    }

                    list.Add(value);
                    continue;
                }

                inputs[parameter.Name] = CommandLineValueConverter.ToJson(parameter.ParameterType, value);
                continue;
            }

            if (isLong && groups.TryGetValue(key, out var group))
            {
                if (groupJson.ContainsKey(group.Name))
                {
                    throw new CommandLineUsageException($"Input '{group.Name}' was specified more than once.");
                }

                var text = ResolveValue(RequireValue("--" + name, inlineValue, arguments, ref index), ref stdinConsumed);
                groupJson[group.Name] = ParseGroupJson(group, text);
                continue;
            }

            if (isLong && inlineValue is null && name.StartsWith("no-", StringComparison.OrdinalIgnoreCase)
                && byKey.TryGetValue(OperationNaming.ToMatchKey(name.Substring(3)), out var negated)
                && CommandLineValueConverter.IsBoolean(negated.ParameterType))
            {
                inputs[negated.Name] = JsonSerializer.SerializeToElement(false);
                continue;
            }

            var positionalsFilled = positionals.All(positional =>
                !CommandLineValueConverter.TryGetCollectionElementType(positional.ParameterType, out _) && inputs.ContainsKey(positional.Name));
            if (isLong && TryApplyGlobal(name, inlineValue, arguments, ref index, state, positionalsFilled))
            {
                continue;
            }

            var validFlags = parameters.Select(static parameter => "--" + OperationNaming.ToKebabCase(parameter.Name))
                .Concat(groups.Values.Select(static group => "--" + OperationNaming.ToKebabCase(group.Name)))
                .Concat(GlobalFlagNames());
            throw new CommandLineUsageException($"Unknown flag '{FlagOnly(token)}' for operation '{operation.Name}'. Valid flags: {string.Join(", ", validFlags)}.");
        }

        foreach (var entry in groupJson)
        {
            var group = groups.Values.First(candidate => candidate.Name == entry.Key);
            foreach (var property in entry.Value.EnumerateObject())
            {
                var member = group.Members.FirstOrDefault(candidate => OperationNaming.ToMatchKey(candidate.Name) == OperationNaming.ToMatchKey(property.Name))
                    ?? throw new CommandLineUsageException(
                        $"Unknown property '{property.Name}' in --{OperationNaming.ToKebabCase(group.Name)}. Valid properties: {string.Join(", ", group.Members.Select(static candidate => candidate.Name))}.");
                if (!inputs.ContainsKey(member.Name) && !collections.ContainsKey(member.Name))
                {
                    inputs[member.Name] = property.Value.Clone();
                }
            }
        }

        foreach (var entry in collections)
        {
            var parameter = parameters.First(candidate => string.Equals(candidate.Name, entry.Key, StringComparison.OrdinalIgnoreCase));
            CommandLineValueConverter.TryGetCollectionElementType(parameter.ParameterType, out var elementType);
            inputs[parameter.Name] = CommandLineValueConverter.ToJsonArray(elementType, entry.Value);
        }

        return inputs;
    }

    private sealed record ExpansionGroup(string Name, IReadOnlyList<OperationParameterDescriptor> Members);

    // An expanded parameter object also accepts one JSON object under its own name, unless a real parameter already uses it.
    private static Dictionary<string, OperationParameterDescriptor> IndexByMatchKey(OperationParameterDescriptor[] parameters)
    {
        var byKey = new Dictionary<string, OperationParameterDescriptor>(StringComparer.Ordinal);
        foreach (var parameter in parameters)
        {
            byKey[OperationNaming.ToMatchKey(parameter.Name)] = parameter;
        }

        return byKey;
    }

    private Dictionary<string, ExpansionGroup> ExpansionGroups(
        OperationParameterDescriptor[] parameters,
        Dictionary<string, OperationParameterDescriptor> byKey)
    {
        var groups = new Dictionary<string, ExpansionGroup>(StringComparer.Ordinal);
        foreach (var group in parameters.Where(static parameter => parameter.ExpandedFrom is not null)
                     .GroupBy(static parameter => parameter.ExpandedFrom!, StringComparer.Ordinal))
        {
            var key = OperationNaming.ToMatchKey(group.Key);
            if (!byKey.ContainsKey(key) && !IsReservedFlagKey(key, byKey))
            {
                groups[key] = new ExpansionGroup(group.Key, group.ToArray());
            }
        }

        return groups;
    }

    private bool IsReservedFlagKey(string key, Dictionary<string, OperationParameterDescriptor> byKey) =>
        OutputKeys.Contains(key)
        || key is "fields" or "help"
        || IsBooleanBuiltin(key)
        || _hostOptions.ContainsKey(key)
        || (key.StartsWith("no", StringComparison.Ordinal)
            && byKey.TryGetValue(key.Substring(2), out var negated)
            && CommandLineValueConverter.IsBoolean(negated.ParameterType));

    private static JsonElement ParseGroupJson(ExpansionGroup group, string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                return document.RootElement.Clone();
            }
        }
        catch (JsonException)
        {
        }

        throw new CommandLineUsageException($"Invalid --{OperationNaming.ToKebabCase(group.Name)} value. Expected a JSON object.");
    }

    private static string DuplicateInputMessage(OperationParameterDescriptor parameter) =>
        $"Input '{parameter.Name}' was specified more than once, as both a positional argument and --{OperationNaming.ToKebabCase(parameter.Name)}.";

    private static JsonElement ReadBooleanSwitch(string token, string? inlineValue, string[] arguments, ref int index)
    {
        if (inlineValue is not null)
        {
            return JsonSerializer.SerializeToElement(ParseSwitch(token, inlineValue));
        }

        if (index + 1 < arguments.Length && bool.TryParse(arguments[index + 1], out var explicitValue))
        {
            index++;
            return JsonSerializer.SerializeToElement(explicitValue);
        }

        return JsonSerializer.SerializeToElement(true);
    }

    private string ResolveValue(string value, ref bool stdinConsumed)
    {
        if (value == "-")
        {
            if (stdinConsumed)
            {
                throw new CommandLineUsageException("Standard input ('-') can only supply one value.");
            }

            stdinConsumed = true;
            return (_options.Input ?? Console.In).ReadToEnd();
        }

        if (value.StartsWith("@@", StringComparison.Ordinal))
        {
            return value.Substring(1);
        }

        if (value.StartsWith("@", StringComparison.Ordinal) && value.Length > 1)
        {
            var path = value.Substring(1);
            try
            {
                return File.ReadAllText(path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                throw new CommandLineUsageException($"Cannot read value from file '{path}': {exception.Message} Use '@@' for a literal leading '@'.");
            }
        }

        return value;
    }

    private void InjectGlobalValues(OperationDescriptor operation, Dictionary<string, JsonElement> inputs, GlobalState state)
    {
        foreach (var option in _options.GlobalOptions)
        {
            if (option.InjectAs is null || !state.HostValues.TryGetValue(option.InjectAs, out var value))
            {
                continue;
            }

            var parameter = operation.Parameters.FirstOrDefault(candidate =>
                !candidate.IsAmbient
                && OperationNaming.ToMatchKey(candidate.Name) == OperationNaming.ToMatchKey(option.InjectAs));
            if (parameter is not null && !inputs.ContainsKey(parameter.Name))
            {
                inputs[parameter.Name] = CommandLineValueConverter.ToJson(parameter.ParameterType, value);
            }
        }
    }

    private IEnumerable<string> GlobalFlagNames() =>
        new[] { "--output", "--format", "--fields", "--full", "--headers", "--confirm", "--yes", "--help", "-h" }
            .Concat(_options.GlobalOptions.Select(static option => "--" + option.FlagName));

    private sealed class GlobalState
    {
        public IAgentOutputRenderer? Renderer { get; set; }

        public string? OutputFormat { get; set; }

        public IReadOnlyList<string>? Fields { get; set; }

        public bool Full { get; set; }

        public bool Headers { get; set; }

        public bool Confirm { get; set; }

        public bool Yes { get; set; }

        public Dictionary<string, string> HostValues { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Builds the category tree once from the catalog's operations, keyed case-insensitively at every level, so
    /// routing and help rendering never need to re-scan the flat operation list.
    /// </summary>
    private static CommandNode BuildCommandTree(IReadOnlyList<OperationDescriptor> operations)
    {
        var root = new CommandNode();

        foreach (var operation in operations)
        {
            var segments = OperationCatalog.GetCategorySegments(operation.Category);
            var node = root;
            foreach (var segment in segments)
            {
                if (!node.Categories.TryGetValue(segment, out var child))
                {
                    child = new CommandNode();
                    node.Categories[segment] = child;
                }

                node = child;
            }

            node.Operations[operation.Name] = operation;
            foreach (var alias in operation.Aliases)
            {
                node.Operations[alias] = operation;
            }
        }

        AddKebabAliases(root);
        return root;
    }

    private static void AddKebabAliases(CommandNode node)
    {
        foreach (var entry in node.Operations.ToArray())
        {
            var kebab = OperationNaming.ToKebabCase(entry.Key);
            if (!node.Operations.ContainsKey(kebab))
            {
                node.Operations[kebab] = entry.Value;
            }
        }

        foreach (var child in node.Categories.Values)
        {
            AddKebabAliases(child);
        }
    }

    private string RenderNodeHelp(CommandNode node, IReadOnlyList<string> pathSegments)
    {
        var prefix = pathSegments.Count == 0 ? string.Empty : string.Join(" ", pathSegments) + " ";
        var lines = new List<string>
        {
            pathSegments.Count == 0
                ? "Available operations:"
                : $"Available operations under '{string.Join(" ", pathSegments)}':",
        };

        var operationNames = node.Operations.Values
            .Distinct()
            .Select(operation => (Name: OperationNaming.ToKebabCase(operation.Name), operation.Description))
            .OrderBy(static operation => operation.Name, StringComparer.Ordinal)
            .Select(operation => $"  {prefix}{operation.Name,-20} {operation.Description}");
        lines.AddRange(operationNames);

        if (node.Categories.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add("Categories:");
            var categoryLines = node.Categories
                .OrderBy(static entry => entry.Key, StringComparer.Ordinal)
                .Select(entry => $"  {prefix}{entry.Key,-20} ({CountOperations(entry.Value)} operations)");
            lines.AddRange(categoryLines);
        }

        if (pathSegments.Count == 0 && node.Categories.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add("Use '<category> [<sub-category> ...] --help' to explore a category, then invoke an operation by its displayed path.");
        }

        return string.Join("\n", lines);
    }

    private static string RenderUnknownOperation(string token, CommandNode node, IReadOnlyList<string> pathSegments)
    {
        var prefix = pathSegments.Count == 0 ? string.Empty : string.Join(" ", pathSegments) + " ";
        var names = node.Operations.Values
            .Distinct()
            .Select(static operation => OperationNaming.ToKebabCase(operation.Name))
            .Concat(node.Categories.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray();
        var lines = new List<string> { $"Unknown operation '{token}'." };
        var suggestions = Suggest(token, node.Operations.Keys.Select(static name => OperationNaming.ToKebabCase(name)).Concat(node.Categories.Keys).Distinct(StringComparer.OrdinalIgnoreCase));
        if (suggestions.Count > 0)
        {
            lines.Add($"Did you mean: {string.Join(", ", suggestions.Select(suggestion => prefix + suggestion))}?");
        }

        lines.Add(string.Empty);
        lines.Add(pathSegments.Count == 0 ? "Available operations:" : $"Available operations under '{string.Join(" ", pathSegments)}':");
        lines.Add("  " + string.Join(", ", names));
        lines.Add(string.Empty);
        lines.Add($"Run '{(prefix.Length == 0 ? string.Empty : prefix)}--help' to list operations with descriptions.");
        return string.Join("\n", lines);
    }

    private static IReadOnlyList<string> Suggest(string token, IEnumerable<string> candidates)
    {
        var target = OperationNaming.ToMatchKey(token);
        if (target.Length < 2)
        {
            return [];
        }

        var threshold = Math.Max(2, target.Length / 3);
        return candidates
            .Select(candidate =>
            {
                var key = OperationNaming.ToMatchKey(candidate);
                var distance = key.Contains(target, StringComparison.Ordinal)
                    ? 0
                    : EditDistance(target, key);
                return (Candidate: candidate, Distance: distance);
            })
            .Where(entry => entry.Distance <= threshold)
            .OrderBy(static entry => entry.Distance)
            .ThenBy(static entry => entry.Candidate, StringComparer.Ordinal)
            .Take(3)
            .Select(static entry => entry.Candidate)
            .ToArray();
    }

    private static int EditDistance(string left, string right)
    {
        var previous = new int[right.Length + 1];
        var current = new int[right.Length + 1];
        for (var column = 0; column <= right.Length; column++)
        {
            previous[column] = column;
        }

        for (var row = 1; row <= left.Length; row++)
        {
            current[0] = row;
            for (var column = 1; column <= right.Length; column++)
            {
                var cost = left[row - 1] == right[column - 1] ? 0 : 1;
                current[column] = Math.Min(Math.Min(current[column - 1] + 1, previous[column] + 1), previous[column - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[right.Length];
    }

    private static int CountOperations(CommandNode node) =>
        node.Operations.Values.Distinct().Count() + node.Categories.Values.Sum(CountOperations);

    private string RenderOperationHelp(OperationDescriptor operation)
    {
        var parameters = operation.Parameters.Where(static parameter => !parameter.IsAmbient).ToArray();
        var commandPath = GetCommandPath(operation);
        var lines = new List<string>
        {
            $"{OperationNaming.ToKebabCase(operation.Name)}: {operation.Description}",
            string.Empty,
            $"Usage: {RenderUsage(operation)}",
        };

        if (parameters.Length > 0)
        {
            lines.Add(string.Empty);
            lines.Add("Operation flags:");
            lines.AddRange(parameters.Select(RenderParameterHelp));
            lines.AddRange(ExpansionGroups(parameters, IndexByMatchKey(parameters)).Values.Select(group =>
                $"  --{OperationNaming.ToKebabCase(group.Name)} <json> (optional) - all of the above {group.Name} members as one JSON object; explicit flags win"));
        }

        if (operation.Examples.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add("Examples:");
            lines.AddRange(operation.Examples.Select(example => $"  {commandPath}{(string.IsNullOrWhiteSpace(example) ? string.Empty : " " + example.Trim())}"));
        }

        lines.Add(string.Empty);
        lines.Add(RenderGlobalFlags());
        return string.Join("\n", lines);
    }

    private static string GetCommandPath(OperationDescriptor operation) =>
        string.Join(" ", OperationCatalog.GetCategorySegments(operation.Category).Append(OperationNaming.ToKebabCase(operation.Name)));

    private static string RenderUsage(OperationDescriptor operation)
    {
        var parameters = operation.Parameters.Where(static parameter => !parameter.IsAmbient).ToArray();
        var positionals = parameters.Where(static parameter => parameter.Position is not null).OrderBy(static parameter => parameter.Position).Select(parameter =>
        {
            var repeat = CommandLineValueConverter.TryGetCollectionElementType(parameter.ParameterType, out _) ? "..." : string.Empty;
            var text = $"<{OperationNaming.ToKebabCase(parameter.Name)}>{repeat}";
            return IsRequired(parameter) ? text : $"[{text}]";
        });
        var flags = parameters.Where(static parameter => parameter.Position is null).Select(parameter =>
        {
            var text = $"--{OperationNaming.ToKebabCase(parameter.Name)}{(CommandLineValueConverter.IsBoolean(parameter.ParameterType) ? string.Empty : $" <{FriendlyTypeName(parameter)}>")}";
            return IsRequired(parameter) ? text : $"[{text}]";
        });
        return string.Join(" ", new[] { GetCommandPath(operation) }.Concat(positionals).Concat(flags));
    }

    private static bool IsRequired(OperationParameterDescriptor parameter) => parameter.IsRequired;

    private static string RenderParameterHelp(OperationParameterDescriptor parameter)
    {
        var flag = $"--{OperationNaming.ToKebabCase(parameter.Name)}";
        var isBoolean = CommandLineValueConverter.IsBoolean(parameter.ParameterType);
        var text = isBoolean ? $"  {flag} [true|false]" : $"  {flag} <{FriendlyTypeName(parameter, detailed: true)}>";
        var traits = new List<string> { IsRequired(parameter) ? "required" : "optional" };
        if (parameter.Position is { } position)
        {
            traits.Add($"positional {position + 1}");
        }

        if (parameter.IsOptional && parameter.DefaultValue is not null && parameter.DefaultValue is not DBNull)
        {
            traits.Add($"default: {parameter.DefaultValue}");
        }

        if (isBoolean)
        {
            traits.Add($"--no-{OperationNaming.ToKebabCase(parameter.Name)} sets false");
        }

        text += $" ({string.Join(", ", traits)})";
        return string.IsNullOrWhiteSpace(parameter.Description) ? text : $"{text} - {parameter.Description}";
    }

    private string RenderGlobalFlags()
    {
        var lines = new List<string>
        {
            "Global flags (before the operation name, or after it when the operation has no parameter of that name):",
            "  --output <toon|json> (alias: --format)",
            "  --fields <name,...>",
            "  --full",
            "  --headers",
            "  --confirm",
            "  --yes (requires --confirm for dangerous operations)",
            "  --help, -h",
        };
        lines.AddRange(_options.GlobalOptions.Select(option =>
            $"  --{option.FlagName} <value>{(string.IsNullOrWhiteSpace(option.Description) ? string.Empty : " - " + option.Description)}{(option.InjectAs is null ? string.Empty : $" (sets '{OperationNaming.ToKebabCase(option.InjectAs)}' on operations that declare it)")}"));
        lines.Add("Values: '@path' reads a file ('@@' for a literal '@'), '-' reads standard input.");
        return string.Join("\n", lines);
    }

    private static string FriendlyTypeName(OperationParameterDescriptor parameter, bool detailed = false)
    {
        try
        {
            return DescribeParameterType(parameter, detailed);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return "json";
        }
    }

    private static string DescribeParameterType(OperationParameterDescriptor parameter, bool detailed)
    {
        if (parameter.SchemaType is not { } schemaType)
        {
            return FriendlyTypeName(parameter.ParameterType, detailed);
        }

        var name = OperationTypeNames.Format(parameter);
        if (!detailed)
        {
            return name;
        }

        var model = CommandLineValueConverter.TryGetCollectionElementType(schemaType, out var element) ? element : schemaType;
        var properties = DescribeProperties(Nullable.GetUnderlyingType(model) ?? model);
        return properties.Length > 0 ? $"{name[..^1]}: {string.Join(", ", properties)})" : name;
    }

    private static string FriendlyTypeName(Type type, bool detailed = false, int depth = 0)
    {
        var target = Nullable.GetUnderlyingType(type) ?? type;
        if (target == typeof(bool))
        {
            return "boolean";
        }

        if (target.IsEnum)
        {
            return string.Join("|", Enum.GetNames(target));
        }

        if (target == typeof(byte) || target == typeof(sbyte) || target == typeof(short) || target == typeof(ushort)
            || target == typeof(int) || target == typeof(uint) || target == typeof(long) || target == typeof(ulong))
        {
            return "integer";
        }

        if (target == typeof(float) || target == typeof(double) || target == typeof(decimal))
        {
            return "number";
        }

        if (target == typeof(string) || target == typeof(char) || target == typeof(Guid) || target == typeof(DateTime)
            || target == typeof(DateTimeOffset) || target == typeof(TimeSpan) || target == typeof(Uri) || target == typeof(Version)
            || target.FullName is "System.DateOnly" or "System.TimeOnly")
        {
            return "string";
        }

        if (OperationTypeNames.IsJsonDocumentType(target))
        {
            return "json";
        }

        if (CommandLineValueConverter.TryGetCollectionElementType(target, out var element))
        {
            var elementName = depth >= MaxTypeNameDepth ? "json" : FriendlyTypeName(element, depth: depth + 1);
            if (element.IsEnum || (Nullable.GetUnderlyingType(element)?.IsEnum ?? false))
            {
                elementName = $"({elementName})";
            }

            return elementName + "[]" + (detailed ? " (repeatable)" : string.Empty);
        }

        if (target == typeof(object) || target == typeof(JsonElement) || target == typeof(JsonDocument) || typeof(System.Text.Json.Nodes.JsonNode).IsAssignableFrom(target))
        {
            return "json";
        }

        if (typeof(System.Collections.IDictionary).IsAssignableFrom(target)
            || target.GetInterfaces().Append(target).Any(static candidate => candidate.IsGenericType && candidate.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>)))
        {
            return "object (JSON map)";
        }

        var properties = detailed ? DescribeProperties(target) : [];
        return properties.Length > 0 ? $"object (JSON: {string.Join(", ", properties)})" : "object (JSON)";
    }

    private static string[] DescribeProperties(Type type) =>
        type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Where(static property => property.CanRead && property.GetIndexParameters().Length == 0)
            .Select(static property => JsonNamingPolicy.CamelCase.ConvertName(property.Name))
            .ToArray();
    /// <summary>
    /// A single level of the category tree: operations reachable directly at this level (keyed by name and by
    /// each alias, case-insensitively) plus nested category nodes (keyed by category segment, case-insensitively).
    /// </summary>
    private sealed class CommandNode
    {
        public Dictionary<string, OperationDescriptor> Operations { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, CommandNode> Categories { get; } = new(StringComparer.OrdinalIgnoreCase);
    }
}

