using System.Text.Json;
using System.Text.Json.Nodes;

namespace DotNetAgentSurface.Core;

/// <summary>
/// Formats parameter types as the C#-style names agents and people read in help text and generated skills, never the
/// CLR names such as <c>Nullable`1</c> or <c>List`1</c>.
/// </summary>
public static class OperationTypeNames
{
    private const int MaxDepth = 8;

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
        return Format(type, [], 0);
    }

    private static string Format(Type type, HashSet<Type> active, int depth)
    {
        if (Nullable.GetUnderlyingType(type) is { } underlying)
        {
            return IsJsonDocumentType(underlying) ? "json" : Format(underlying, active, depth) + "?";
        }

        if (IsJsonDocumentType(type))
        {
            return "json";
        }

        if (Keywords.TryGetValue(type, out var keyword))
        {
            return keyword;
        }

        if (depth >= MaxDepth || !active.Add(type))
        {
            return Fallback(type);
        }

        try
        {
            if (type.IsArray)
            {
                return Format(type.GetElementType()!, active, depth + 1) + "[]";
            }

            if (TryGetDictionaryTypes(type, out var key, out var value))
            {
                return $"Dictionary<{Format(key, active, depth + 1)}, {Format(value, active, depth + 1)}>";
            }

            if (TryGetSequenceElementType(type, out var element))
            {
                return Format(element, active, depth + 1) + "[]";
            }

            if (type.IsGenericType)
            {
                return $"{SimpleName(type)}<{string.Join(", ", type.GetGenericArguments().Select(argument => Format(argument, active, depth + 1)))}>";
            }

            return type.Name;
        }
        finally
        {
            active.Remove(type);
        }
    }

    private static string Fallback(Type type) =>
        type != typeof(string) && typeof(System.Collections.IEnumerable).IsAssignableFrom(type) ? "json" : SimpleName(type);

    private static string SimpleName(Type type)
    {
        var name = type.Name;
        var tick = name.IndexOf('`');
        return tick >= 0 ? name[..tick] : name;
    }
    /// <summary>
    /// Formats <paramref name="parameter"/>: <c>json (Model)</c> when <see cref="OperationParameterDescriptor.SchemaType"/> is
    /// set, otherwise the formatted <see cref="OperationParameterDescriptor.ParameterType"/>.
    /// </summary>
    public static string Format(OperationParameterDescriptor parameter)
    {
        Guard.ThrowIfNull(parameter);
        try
        {
            return parameter.SchemaType is { } schemaType ? $"json ({Format(schemaType)})" : Format(parameter.ParameterType);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return "json";
        }
    }

    /// <summary>
    /// Returns whether <paramref name="type"/> is a JSON document object model that holds one arbitrary JSON value:
    /// <see cref="JsonElement"/>, <see cref="JsonDocument"/>, any <see cref="JsonNode"/> (including <see cref="JsonObject"/>,
    /// <see cref="JsonArray"/> and <see cref="JsonValue"/>), or any Newtonsoft.Json <c>JToken</c> subclass such as
    /// <c>JObject</c>, <c>JArray</c> and <c>JValue</c> (matched by name, so no Newtonsoft.Json reference is needed).
    /// A <see cref="Nullable{T}"/> wrapper is ignored. Such types are rendered as <c>json</c> and described by a schema
    /// that accepts any JSON value rather than reflecting over their CLR members.
    /// </summary>
    public static bool IsJsonDocumentType(Type type)
    {
        Guard.ThrowIfNull(type);

        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(JsonElement) || type == typeof(JsonDocument) || typeof(JsonNode).IsAssignableFrom(type))
        {
            return true;
        }

        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.FullName == "Newtonsoft.Json.Linq.JToken")
            {
                return true;
            }
        }

        return false;
    }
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
