using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace DotNetAgentSurface.Core;

/// <summary>
/// Generates the JSON Schema for an operation's inputs with <see cref="AIJsonUtilities"/>, the same generator the
/// ModelContextProtocol SDK uses for <c>McpServerTool</c>, so schemas match it for the same method and
/// <see cref="JsonSerializerOptions"/>. Ambient (host-injected) parameters are excluded. Generation never fails: a
/// model too deep for <see cref="JsonSerializerOptions.MaxDepth"/> is described to a bounded depth, a JSON document
/// type such as <see cref="JsonElement"/> or Newtonsoft's <c>JObject</c> is described as any JSON value, and a type that
/// still cannot be described becomes <c>{}</c> without losing the operation's other parameters.
/// </summary>
public sealed class OperationSchemaGenerator
{
    private const int FallbackMaxDepth = 256;
    private const int MaxSchemaNesting = 8;

    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = 2 * FallbackMaxDepth };

    private readonly JsonSerializerOptions _serializerOptions;
    private readonly Lazy<JsonSerializerOptions> _deepOptions;

    /// <param name="serializerOptions">
    /// The options that drive property naming, converters and ignore rules. They should be the options the invoker uses
    /// to bind inputs. Defaults to <see cref="JsonSerializerDefaults.Web"/>.
    /// </param>
    public OperationSchemaGenerator(JsonSerializerOptions? serializerOptions = null)
    {
        _serializerOptions = serializerOptions ?? new JsonSerializerOptions(JsonSerializerDefaults.Web);
        _serializerOptions.MakeReadOnly(populateMissingResolver: true);
        _deepOptions = new Lazy<JsonSerializerOptions>(() =>
        {
            var deep = new JsonSerializerOptions(_serializerOptions) { MaxDepth = FallbackMaxDepth };
            deep.MakeReadOnly(populateMissingResolver: true);
            return deep;
        });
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

        var root = CreateFunctionSchema(operation, inference);
        if (root["properties"] is not JsonObject properties)
        {
            return JsonDocument.Parse(root.ToJsonString());
        }

        if (operation.Expansions.Count > 0)
        {
            Flatten(operation, root, properties, inference);
        }

        foreach (var parameter in operation.Parameters.Where(static parameter => parameter.SchemaType is not null && !parameter.IsAmbient))
        {
            if (properties.ContainsKey(parameter.Name))
            {
                properties[parameter.Name] = CreateSchema(parameter.SchemaType!, parameter.Description, hasDefaultValue: false, defaultValue: null, inference, parameter.Name);
            }
        }

        foreach (var parameter in operation.Parameters.Where(static parameter => parameter.SchemaType is null && parameter.ExpandedFrom is null && !parameter.IsAmbient
            && OperationTypeNames.IsJsonDocumentType(parameter.ParameterType)))
        {
            if (properties.ContainsKey(parameter.Name))
            {
                properties[parameter.Name] = AnyJson(parameter.Description);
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

    /// <summary>
    /// Generates the JSON Schema of a bare <paramref name="type"/> with the same safeguards as
    /// <see cref="GenerateInputSchema"/>: a model too deep for the serializer depth limit is pruned to a bounded depth
    /// with <c>{}</c>, a JSON document type is described as any JSON value, cyclic models use <c>$ref</c> pointers that
    /// resolve within the returned document, and a type that cannot be described becomes <c>{}</c>. It never throws for
    /// a non-null type.
    /// </summary>
    /// <param name="type">The type to describe, such as a response or result type.</param>
    /// <param name="description">An optional description set on the schema.</param>
    /// <returns>The schema as a JSON document owned by the caller.</returns>
    public JsonDocument GenerateTypeSchema(Type type, string? description = null)
    {
        Guard.ThrowIfNull(type);

        var node = CreateSchema(type, description, hasDefaultValue: false, defaultValue: null, new AIJsonSchemaCreateOptions(), propertyName: null);
        return JsonDocument.Parse(node.ToJsonString(), DocumentOptions);
    }

    private JsonObject CreateFunctionSchema(OperationDescriptor operation, AIJsonSchemaCreateOptions inference)
    {
        try
        {
            var schema = AIJsonUtilities.CreateFunctionJsonSchema(
                operation.Method,
                title: string.Empty,
                description: string.Empty,
                serializerOptions: _serializerOptions,
                inferenceOptions: inference);
            if (JsonNode.Parse(schema.GetRawText(), documentOptions: DocumentOptions) is JsonObject parsed)
            {
                return parsed;
            }
        }
        catch (Exception exception) when (IsSchemaFailure(exception))
        {
        }

        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (var parameter in operation.Parameters.Where(static parameter => !parameter.IsAmbient))
        {
            properties[parameter.Name] = CreateMemberSchema(parameter, inference);
            if (parameter.IsRequired)
            {
                required.Add(parameter.Name);
            }
        }

        return new JsonObject { ["type"] = "object", ["properties"] = properties, ["required"] = required };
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
                properties[parameter.Name] = CreateMemberSchema(parameter, inference);
            }

            if (parameter.IsRequired)
            {
                required.Add(parameter.Name);
            }
        }

        root["required"] = required;
    }

    private JsonNode CreateMemberSchema(OperationParameterDescriptor parameter, AIJsonSchemaCreateOptions inference)
    {
        var hasDefault = parameter.IsOptional && parameter.DefaultValue is not null;
        return CreateSchema(parameter.ParameterType, parameter.Description, hasDefault, hasDefault ? parameter.DefaultValue : null, inference, parameter.Name);
    }

    private JsonNode CreateSchema(Type type, string? description, bool hasDefaultValue, object? defaultValue, AIJsonSchemaCreateOptions inference, string? propertyName)
    {
        if (OperationTypeNames.IsJsonDocumentType(type))
        {
            return AnyJson(description);
        }

        try
        {
            return Create(_serializerOptions, prune: false);
        }
        catch (Exception exception) when (IsSchemaFailure(exception))
        {
        }

        try
        {
            return Create(_deepOptions.Value, prune: true);
        }
        catch (Exception exception) when (IsSchemaFailure(exception))
        {
            return AnyJson(description);
        }

        JsonNode Create(JsonSerializerOptions options, bool prune)
        {
            var schema = AIJsonUtilities.CreateJsonSchema(
                type,
                description: description,
                hasDefaultValue: hasDefaultValue,
                defaultValue: defaultValue,
                serializerOptions: options,
                inferenceOptions: inference);
            var node = JsonNode.Parse(schema.GetRawText(), documentOptions: DocumentOptions)!;
            if (propertyName is not null)
            {
                RebaseReferences(node, "#/properties/" + propertyName.Replace("~", "~0").Replace("/", "~1"));
            }

            return prune ? Prune(node, 0) : node;
        }
    }

    // A schema embedded under properties/<name> keeps its own root-relative $ref pointers valid only after this rebasing.
    private static void RebaseReferences(JsonNode? node, string prefix)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var pair in obj.ToArray())
                {
                    if (pair.Key == "$ref" && pair.Value is JsonValue value && value.TryGetValue<string>(out var reference) && reference.StartsWith("#", StringComparison.Ordinal))
                    {
                        obj[pair.Key] = prefix + reference.Substring(1);
                    }
                    else
                    {
                        RebaseReferences(pair.Value, prefix);
                    }
                }

                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    RebaseReferences(item, prefix);
                }

                break;
        }
    }

    private static JsonObject AnyJson(string? description)
    {
        var schema = new JsonObject();
        if (!string.IsNullOrWhiteSpace(description))
        {
            schema["description"] = description;
        }

        return schema;
    }

    private static JsonNode Prune(JsonNode node, int level)
    {
        if (node is not JsonObject schema)
        {
            return node;
        }

        if (level >= MaxSchemaNesting)
        {
            return new JsonObject();
        }

        if (schema["properties"] is JsonObject properties)
        {
            foreach (var pair in properties.ToArray())
            {
                properties[pair.Key] = pair.Value is null ? null : Prune(pair.Value, level + 1);
            }
        }

        foreach (var key in new[] { "items", "additionalProperties", "not" })
        {
            if (schema[key] is JsonObject child)
            {
                schema[key] = Prune(child, level + 1);
            }
        }

        foreach (var key in new[] { "anyOf", "oneOf", "allOf", "prefixItems" })
        {
            if (schema[key] is JsonArray branches)
            {
                for (var index = 0; index < branches.Count; index++)
                {
                    branches[index] = branches[index] is { } branch ? Prune(branch, key == "prefixItems" ? level + 1 : level) : null;
                }
            }
        }

        return schema;
    }

    private static bool IsSchemaFailure(Exception exception) => exception is not (OutOfMemoryException or StackOverflowException);
}