using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace DotNetAgentSurface.Core;

/// <summary>
/// Generates the JSON Schema for an operation's inputs with <see cref="AIJsonUtilities"/>, the same generator the
/// ModelContextProtocol SDK uses for <c>McpServerTool</c>, so schemas match it for the same method and
/// <see cref="JsonSerializerOptions"/>. Ambient (host-injected) parameters are excluded.
/// </summary>
public sealed class OperationSchemaGenerator
{
    private readonly JsonSerializerOptions _serializerOptions;

    /// <param name="serializerOptions">
    /// The options that drive property naming, converters and ignore rules. They should be the options the invoker uses
    /// to bind inputs. Defaults to <see cref="JsonSerializerDefaults.Web"/>.
    /// </param>
    public OperationSchemaGenerator(JsonSerializerOptions? serializerOptions = null)
    {
        _serializerOptions = serializerOptions ?? new JsonSerializerOptions(JsonSerializerDefaults.Web);
        _serializerOptions.MakeReadOnly(populateMissingResolver: true);
    }

    public JsonDocument GenerateInputSchema(OperationDescriptor operation)
    {
        Guard.ThrowIfNull(operation);

        var ambient = new HashSet<string>(
            operation.Parameters.Where(static parameter => parameter.IsAmbient).Select(static parameter => parameter.Name),
            StringComparer.Ordinal);
        var inference = new AIJsonSchemaCreateOptions
        {
            IncludeParameter = parameter => parameter.Name is null || !ambient.Contains(parameter.Name),
        };

        var schema = AIJsonUtilities.CreateFunctionJsonSchema(
            operation.Method,
            title: string.Empty,
            description: string.Empty,
            serializerOptions: _serializerOptions,
            inferenceOptions: inference);

        if (JsonNode.Parse(schema.GetRawText()) is JsonObject root
            && root["properties"] is JsonObject properties)
        {
            if (operation.Expansions.Count > 0)
            {
                Flatten(operation, root, properties, inference);
            }

            foreach (var parameter in operation.Parameters.Where(static parameter => parameter.SchemaType is not null && !parameter.IsAmbient))
            {
                if (properties.ContainsKey(parameter.Name))
                {
                    var model = AIJsonUtilities.CreateJsonSchema(
                        parameter.SchemaType,
                        description: parameter.Description,
                        serializerOptions: _serializerOptions,
                        inferenceOptions: inference);
                    properties[parameter.Name] = JsonNode.Parse(model.GetRawText());
                }
            }
            foreach (var parameter in operation.Parameters)
            {
                if (!string.IsNullOrWhiteSpace(parameter.Description)
                    && properties[parameter.Name] is JsonObject property
                    && !property.ContainsKey("description"))
                {
                    property["description"] = parameter.Description;
                }
            }

            return JsonDocument.Parse(root.ToJsonString());
        }

        return JsonDocument.Parse(schema.GetRawText());
    }

    // Rebuilds the properties in operation.Parameters order so an expanded parameter's members take its place.
    private void Flatten(OperationDescriptor operation, JsonObject root, JsonObject properties, AIJsonSchemaCreateOptions inference)
    {
        var original = properties.ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);
        properties.Clear();
        var required = new JsonArray();
        foreach (var parameter in operation.Parameters.Where(static parameter => !parameter.IsAmbient))
        {
            if (parameter.ExpandedFrom is null)
            {
                if (original.TryGetValue(parameter.Name, out var existing))
                {
                    properties[parameter.Name] = existing;
                }
            }
            else
            {
                var hasDefault = parameter.IsOptional && parameter.DefaultValue is not null;
                var member = AIJsonUtilities.CreateJsonSchema(
                    parameter.ParameterType,
                    description: parameter.Description,
                    hasDefaultValue: hasDefault,
                    defaultValue: hasDefault ? parameter.DefaultValue : null,
                    serializerOptions: _serializerOptions,
                    inferenceOptions: inference);
                properties[parameter.Name] = JsonNode.Parse(member.GetRawText());
            }

            if (parameter.IsRequired)
            {
                required.Add(parameter.Name);
            }
        }

        root["required"] = required;
    }
}
