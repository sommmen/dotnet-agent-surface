using System.Text.Json;
using System.Text.Json.Nodes;

namespace DotNetAgentSurface.Core;

/// <summary>
/// Formats parameter types as the C#-style names agents and people read in help text and generated skills, never the
/// CLR names such as <c>Nullable`1</c> or <c>List`1</c>.
/// </summary>
public static class OperationTypeNames
{
    private static readonly Dictionary<Type, string> Keywords = new()
    {
        [typeof(bool)] = "bool",
        [typeof(byte)] = "byte",
        [typeof(sbyte)] = "sbyte",
        [typeof(short)] = "short",
        [typeof(ushort)] = "ushort",
        [typeof(int)] = "int",
        [typeof(uint)] = "uint",
        [typeof(long)] = "long",
        [typeof(ulong)] = "ulong",
        [typeof(float)] = "float",
        [typeof(double)] = "double",
        [typeof(decimal)] = "decimal",
        [typeof(char)] = "char",
        [typeof(string)] = "string",
        [typeof(object)] = "object",
        [typeof(void)] = "void",
    };

    /// <summary>
    /// Formats <paramref name="type"/> with C# keywords, <c>T?</c> for nullable values, <c>T[]</c> for arrays and any
    /// other sequence, <c>Dictionary&lt;K, V&gt;</c> for maps, and <c>json</c> for JSON-valued types such as
    /// <see cref="JsonElement"/> and <see cref="JsonNode"/>.
    /// </summary>
    public static string Format(Type type)
    {
        Guard.ThrowIfNull(type);

        if (Nullable.GetUnderlyingType(type) is { } underlying)
        {
            return IsJson(underlying) ? "json" : Format(underlying) + "?";
        }

        if (IsJson(type))
        {
            return "json";
        }

        if (Keywords.TryGetValue(type, out var keyword))
        {
            return keyword;
        }

        if (type.IsArray)
        {
            return Format(type.GetElementType()!) + "[]";
        }

        if (TryGetDictionaryTypes(type, out var key, out var value))
        {
            return $"Dictionary<{Format(key)}, {Format(value)}>";
        }

        if (TryGetSequenceElementType(type, out var element))
        {
            return Format(element) + "[]";
        }

        if (type.IsGenericType)
        {
            var name = type.Name;
            var tick = name.IndexOf('`');
            if (tick >= 0)
            {
                name = name[..tick];
            }

            return $"{name}<{string.Join(", ", type.GetGenericArguments().Select(Format))}>";
        }

        return type.Name;
    }

    /// <summary>
    /// Formats <paramref name="parameter"/>: <c>json (Model)</c> when <see cref="OperationParameterDescriptor.SchemaType"/> is
    /// set, otherwise the formatted <see cref="OperationParameterDescriptor.ParameterType"/>.
    /// </summary>
    public static string Format(OperationParameterDescriptor parameter)
    {
        Guard.ThrowIfNull(parameter);
        return parameter.SchemaType is { } schemaType ? $"json ({Format(schemaType)})" : Format(parameter.ParameterType);
    }

    private static bool IsJson(Type type) =>
        type == typeof(JsonElement) || type == typeof(JsonNode) || type == typeof(JsonObject) || type == typeof(JsonArray) || type == typeof(JsonDocument);

    private static bool TryGetDictionaryTypes(Type type, out Type key, out Type value)
    {
        foreach (var candidate in type.IsInterface ? [type, .. type.GetInterfaces()] : type.GetInterfaces().Prepend(type))
        {
            if (candidate.IsGenericType
                && candidate.GetGenericTypeDefinition() is var definition
                && (definition == typeof(IDictionary<,>) || definition == typeof(IReadOnlyDictionary<,>) || definition == typeof(Dictionary<,>)))
            {
                var arguments = candidate.GetGenericArguments();
                key = arguments[0];
                value = arguments[1];
                return true;
            }
        }

        key = value = typeof(object);
        return false;
    }

    private static bool TryGetSequenceElementType(Type type, out Type element)
    {
        foreach (var candidate in type.IsInterface ? [type, .. type.GetInterfaces()] : type.GetInterfaces().Prepend(type))
        {
            if (candidate.IsGenericType && candidate.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            {
                element = candidate.GetGenericArguments()[0];
                return true;
            }
        }

        element = typeof(object);
        return false;
    }
}
