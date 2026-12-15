using System.Text.Json;
using System.Text.Json.Nodes;
using DotNetAgentSurface.CommandLine;
using DotNetAgentSurface.Core;

namespace DotNetAgentSurface.Hosting;

/// <summary>One parsed JSON-lines request.</summary>
internal sealed record ServeRequest(
    string? Command,
    string? Operation,
    Dictionary<string, JsonElement> Inputs,
    bool Confirm,
    bool Yes,
    bool Full,
    string? Credential);

internal readonly record struct ServeEnvelope(int ExitCode, string? Code, string? Error, string? Output, IReadOnlyDictionary<string, object?>? SideEffects);

internal static class ServeProtocol
{
    private static readonly HashSet<string> RequestFields = new(["operation", "inputs", "confirm", "yes", "full", "credential", "command"], StringComparer.Ordinal);

    internal static ServeRequest Parse(string line)
    {
        using var document = ParseDocument(line);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new AgentSurfaceConfigurationException("The request must be a JSON object.");
        }

        RejectUnknownFields(root);
        if (ReadString(root, "command") is { } command)
        {
            return ParseCommand(command);
        }

        var operation = ReadString(root, "operation");
        if (string.IsNullOrWhiteSpace(operation))
        {
            throw new AgentSurfaceConfigurationException("The request needs an \"operation\" or a {\"command\":\"exit\"}.");
        }

        return new ServeRequest(null, operation, ReadInputs(root), ReadBoolean(root, "confirm"), ReadBoolean(root, "yes"), ReadBoolean(root, "full"), ReadString(root, "credential"));
    }

    private static ServeRequest ParseCommand(string command) =>
        command.Equals("exit", StringComparison.OrdinalIgnoreCase)
            ? new ServeRequest("exit", null, [], false, false, false, null)
            : throw new AgentSurfaceConfigurationException($"Unknown command '{command}'. The only command is 'exit'.");

    private static JsonDocument ParseDocument(string line)
    {
        try
        {
            return JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            throw new AgentSurfaceConfigurationException("The request is not valid JSON. Send one JSON object per line.");
        }
    }

    private static void RejectUnknownFields(JsonElement root)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (!RequestFields.Contains(property.Name))
            {
                throw new AgentSurfaceConfigurationException($"Unknown request field '{property.Name}'. Fields: operation, inputs, confirm, yes, full, credential, command.");
            }
        }
    }

    private static Dictionary<string, JsonElement> ReadInputs(JsonElement root)
    {
        var inputs = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        if (!root.TryGetProperty("inputs", out var inputsElement) || inputsElement.ValueKind == JsonValueKind.Null)
        {
            return inputs;
        }

        if (inputsElement.ValueKind != JsonValueKind.Object)
        {
            throw new AgentSurfaceConfigurationException("\"inputs\" must be a JSON object.");
        }

        foreach (var property in inputsElement.EnumerateObject())
        {
            inputs[property.Name] = property.Value.Clone();
        }

        return inputs;
    }

    internal static OperationDescriptor Resolve(OperationCatalog catalog, string requested)
    {
        var tokens = requested.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var key = OperationNaming.ToMatchKey(string.Join(' ', tokens));
        var operations = catalog.Operations;

        var byPath = operations.Where(operation => Leaves(operation).Any(leaf => PathKey(operation, leaf) == key)).ToArray();
        if (byPath.Length == 1)
        {
            return byPath[0];
        }

        if (tokens.Length == 1)
        {
            var byName = operations.Where(operation => Leaves(operation).Any(leaf => OperationNaming.ToMatchKey(leaf) == key)).ToArray();
            if (byName.Length == 1)
            {
                return byName[0];
            }

            if (byName.Length > 1)
            {
                throw new AgentSurfaceConfigurationException(
                    $"Operation '{requested}' is ambiguous. Use the full path: {string.Join(", ", byName.Select(OperationCatalog.GetCommandPath))}.");
            }
        }

        var example = operations.Count > 0 ? $" For example '{OperationCatalog.GetCommandPath(operations[0])}'." : string.Empty;
        throw new AgentSurfaceConfigurationException($"Unknown operation '{requested}'.{example}");
    }

    internal static void ValidateInputs(OperationDescriptor operation, Dictionary<string, JsonElement> inputs)
    {
        var parameters = operation.Parameters.Where(static parameter => !parameter.IsAmbient).ToArray();
        var known = new HashSet<string>(parameters.Select(static parameter => parameter.Name), StringComparer.OrdinalIgnoreCase);
        var unknown = inputs.Keys.Where(name => !known.Contains(name)).ToArray();
        if (unknown.Length > 0)
        {
            var listed = parameters.Length == 0 ? "none" : string.Join(", ", parameters.Select(static parameter => parameter.Name));
            throw new AgentSurfaceConfigurationException($"Unknown input {string.Join(", ", unknown.Select(static name => $"'{name}'"))} for '{OperationCatalog.GetCommandPath(operation)}'. Inputs: {listed}.");
        }

        var missing = parameters.Where(parameter => parameter.IsRequired && !inputs.ContainsKey(parameter.Name)).Select(static parameter => parameter.Name).ToArray();
        if (missing.Length > 0)
        {
            throw new AgentSurfaceConfigurationException($"Missing required input {string.Join(", ", missing.Select(static name => $"'{name}'"))} for '{OperationCatalog.GetCommandPath(operation)}'.");
        }
    }

    internal static OperationConfirmation Confirmation(ServeRequest request) =>
        request.Confirm && request.Yes
            ? OperationConfirmation.DangerousConfirmed
            : request.Confirm ? OperationConfirmation.Confirmed : OperationConfirmation.None;

    internal static string Success(string output, IReadOnlyDictionary<string, object?> sideEffects) =>
        Envelope(new ServeEnvelope(0, null, null, output, sideEffects));

    internal static string Failure(int exitCode, string code, string error, IReadOnlyDictionary<string, object?>? sideEffects = null) =>
        Envelope(new ServeEnvelope(exitCode, code, error, null, sideEffects));

    internal static string Usage(string error) => Failure(2, "usage", error);

    /// <summary>Renders an invocation result as one response line, mirroring the one-shot command-line adapter.</summary>
    internal static string Render(OperationDescriptor operation, ServeRequest request, OperationInvocationResult invocation, IAgentOutputRenderer renderer)
    {
        if (!invocation.Succeeded)
        {
            return RenderFailure(operation, request, invocation);
        }

        if (operation.IsIdempotent && invocation.Value is OperationNoOp noOp)
        {
            return Success(noOp.Message, invocation.SideEffects);
        }

        if (invocation.Value is string text)
        {
            return request.Full
                ? Usage("full is not supported for this operation's text output: it returns a pre-rendered string, which is written verbatim. Drop full.")
                : Success(text, invocation.SideEffects);
        }

        try
        {
            return Success(renderer.Render(AgentOutputProjector.Project(invocation.Value, null, request.Full)), invocation.SideEffects);
        }
        catch (CommandLineUsageException exception)
        {
            return Usage(exception.Message);
        }
    }

    private static string RenderFailure(OperationDescriptor operation, ServeRequest request, OperationInvocationResult invocation)
    {
        var error = invocation.ErrorIsVerbatim && !string.IsNullOrWhiteSpace(invocation.Error)
            ? invocation.Error!
            : FormatError(invocation.IsConfirmationRequired ? $"{invocation.Error} {ConfirmationHint(operation, request)}" : invocation.Error);
        if (invocation.IsCancelled)
        {
            return Failure(130, "cancelled", error, invocation.SideEffects);
        }

        return invocation.IsUsageError
            ? Failure(2, "usage", error, invocation.SideEffects)
            : Failure(1, "operation_failed", error, invocation.SideEffects);
    }

    private static string Envelope(ServeEnvelope envelope)
    {
        var node = new JsonObject { ["exitCode"] = envelope.ExitCode };
        if (envelope.Code is not null)
        {
            node["code"] = envelope.Code;
        }

        if (envelope.Error is not null)
        {
            node["error"] = envelope.Error;
        }

        if (envelope.Output is not null)
        {
            node["output"] = envelope.Output;
        }

        if (envelope.SideEffects is { Count: > 0 })
        {
            node["sideEffects"] = AgentOutputProjector.Project(envelope.SideEffects, null, includeFullValues: true);
        }

        return node.ToJsonString();
    }

    private static string FormatError(string? error) =>
        string.IsNullOrWhiteSpace(error) ? "Operation failed. Check the supplied inputs and try again." : error.TrimEnd();

    private static string ConfirmationHint(OperationDescriptor operation, ServeRequest request) =>
        operation.SafetyLevel != AgentSafetyLevel.Dangerous
            ? "Set \"confirm\": true."
            : request.Confirm
                ? "\"yes\": true is also required: set \"confirm\": true and \"yes\": true."
                : "It is dangerous: set \"confirm\": true and \"yes\": true.";

    private static IEnumerable<string> Leaves(OperationDescriptor operation) =>
        new[] { operation.Name }.Concat(operation.Aliases);

    private static string PathKey(OperationDescriptor operation, string leaf) =>
        OperationNaming.ToMatchKey(string.Join(' ', OperationCatalog.GetCategorySegments(operation.Category).Append(leaf)));

    private static string? ReadString(JsonElement root, string name) =>
        !root.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null
            ? null
            : element.ValueKind == JsonValueKind.String
                ? element.GetString()
                : throw new AgentSurfaceConfigurationException($"\"{name}\" must be a string.");

    private static bool ReadBoolean(JsonElement root, string name) =>
        !root.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null
            ? false
            : element.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? element.GetBoolean()
                : throw new AgentSurfaceConfigurationException($"\"{name}\" must be true or false.");
}
