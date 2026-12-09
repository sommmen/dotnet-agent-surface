using System.Text.Json;
using System.Text.Json.Nodes;

namespace DotNetAgentSurface.CommandLine;

/// <summary>Applies AXI-oriented output shaping before a result is handed to a format renderer.</summary>
public static class AgentOutputProjector
{
    /// <summary>Default maximum size of a string field value in agent-oriented output.</summary>
    public const int DefaultStringLengthLimit = 1_000;

    private const int DefaultSummaryFieldCount = 4;
    private const string RootArrayPath = "items";

    private static readonly string[] PrimaryFieldNames = ["id", "key", "code", "name", "title", "number", "status", "state", "type", "email"];
    private static readonly string[] PagingPropertyNames =
    [
        "totalCount", "total", "count", "totalItems", "totalPages", "page", "pageNumber", "pageSize", "itemsPerPage",
        "hasNextPage", "hasMore", "nextPage", "skip", "take", "offset", "limit", "continuationToken",
    ];

    private static readonly string[] ListPropertyNames = ["items", "data", "results", "records", "value", "rows"];

    private static readonly string[] MainObjectNames = ["Body", "Json", "data", "result"];
    private static readonly string[] DescriptiveSuffixes = ["Name", "Number", "Code", "Status", "Title"];
    private static readonly string[] ReferenceSuffixes = ["Id", "Url", "Uri"];

    /// <summary>Projects a result into its agent-oriented shape: trims list items, truncates long strings and applies field selection.</summary>
    /// <param name="value">The operation result.</param>
    /// <param name="requestedFields">
    /// Optional <c>--fields</c> names. A plain name (<c>id</c>) selects a column of the primary list: the top-level list, or
    /// otherwise the shallowest list of objects in the result. A dotted name (<c>items.id</c>) selects a column of the list
    /// whose property path equals, or ends with, the part before the last dot (case-insensitive; <c>items</c> matches
    /// <c>Body.items</c>). Several lists can be addressed in one request. When the result is an object without any list of
    /// objects, plain names select properties of its main object (a <c>Body</c>, <c>Json</c>, <c>data</c> or <c>result</c>
    /// property holding an object) or, when there is none or the name is only a root property, of the result itself; a dotted
    /// name such as <c>Body.id</c> selects properties of the object at that path. Selected lists keep only the requested fields, in the requested
    /// order; everything else is rendered as without <c>--fields</c>.
    /// </param>
    /// <param name="includeFullValues">
    /// Keeps every column of every list item at every depth and disables string truncation. Selected fields still apply.
    /// </param>
    /// <param name="stringLengthLimit">Maximum string length before truncation when <paramref name="includeFullValues"/> is false.</param>
    /// <exception cref="CommandLineUsageException">A requested field or collection path does not exist, or the targeted list is not made up of objects.</exception>
    public static JsonNode? Project(
        object? value,
        IReadOnlyCollection<string>? requestedFields,
        bool includeFullValues,
        int stringLengthLimit = DefaultStringLengthLimit)
    {
        if (stringLengthLimit < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(stringLengthLimit));
        }

        var normalized = JsonSerializer.SerializeToNode(value);
        var context = ProjectionContext.Create(normalized, requestedFields, includeFullValues, stringLengthLimit);
        normalized = ProjectNode(normalized, normalized is JsonArray ? RootArrayPath : string.Empty, context);

        if (normalized is JsonArray array)
        {
            var result = new JsonObject
            {
                ["count"] = array.Count,
                ["items"] = array,
            };

            if (array.Count == 0)
            {
                result["message"] = "No results.";
            }

            if (context.ColumnsNote is not null)
            {
                result["columns"] = context.ColumnsNote;
            }

            if (context.WasTruncated)
            {
                result["truncated"] = "Some string values were truncated. Use --full to include complete values.";
            }

            return result;
        }

        if (normalized is JsonObject objectResult)
        {
            if (context.ColumnsNote is not null)
            {
                objectResult["columns"] = context.ColumnsNote;
            }

            if (context.WasTruncated)
            {
                objectResult["truncated"] = "Some string values were truncated. Use --full to include complete values.";
            }
        }

        return normalized;
    }

    private static JsonNode? ProjectNode(JsonNode? node, string path, ProjectionContext context)
    {
        if (node is JsonArray array)
        {
            return ProjectArray(array, path, context);
        }

        if (node is JsonObject objectNode)
        {
            var projected = new JsonObject();
            var keys = context.ObjectSelections.TryGetValue(objectNode, out var selectedKeys)
                ? selectedKeys
                : objectNode.Select(static property => property.Key);
            foreach (var key in keys)
            {
                projected[key] = ProjectNode(objectNode[key], Combine(path, key), context);
            }

            return projected;
        }

        if (!context.IncludeFullValues && node is JsonValue valueNode && valueNode.TryGetValue<string>(out var stringValue) && stringValue.Length > context.StringLengthLimit)
        {
            context.WasTruncated = true;
            return $"{stringValue[..context.StringLengthLimit]}...[truncated, showing {context.StringLengthLimit} of {stringValue.Length} chars]";
        }

        return node?.DeepClone();
    }

    private static JsonArray ProjectArray(JsonArray array, string path, ProjectionContext context)
    {
        var selected = context.Selections.TryGetValue(array, out var selectedFields);
        IReadOnlyCollection<string> fields;
        if (selected)
        {
            fields = selectedFields!;
        }
        else if (context.IncludeFullValues)
        {
            fields = [];
        }
        else
        {
            fields = GetDefaultFields(array, out var totalColumns);
            if (totalColumns > fields.Count)
            {
                context.ColumnsNote ??= $"Showing {fields.Count} of {totalColumns} columns per item; use --full or --fields to choose.";
            }
        }

        var projected = new JsonArray();
        foreach (var item in array)
        {
            if (item is JsonObject itemObject && (selected || fields.Count > 0))
            {
                var projectedItem = new JsonObject();
                foreach (var field in fields)
                {
                    if (itemObject.TryGetPropertyValue(field, out var fieldValue))
                    {
                        projectedItem[field] = ProjectNode(fieldValue, Combine(path, field), context);
                    }
                }

                if (!selected)
                {
                    foreach (var property in itemObject.Where(property => !fields.Contains(property.Key) && context.AddressedPaths.Contains(Combine(path, property.Key))))
                    {
                        projectedItem[property.Key] = ProjectNode(property.Value, Combine(path, property.Key), context);
                    }
                }

                projected.Add(projectedItem);
            }
            else
            {
                projected.Add(ProjectNode(item, path, context));
            }
        }

        return projected;
    }

    private static IReadOnlyCollection<string> GetDefaultFields(JsonArray array, out int totalColumns)
    {
        var properties = new List<string>();
        var scalars = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in array.OfType<JsonObject>())
        {
            foreach (var property in item)
            {
                if (seen.Add(property.Key))
                {
                    properties.Add(property.Key);
                }

                if (IsScalar(property.Value))
                {
                    scalars.Add(property.Key);
                }
            }
        }

        totalColumns = properties.Count;
        return properties
            .Where(scalars.Contains)
            .OrderBy(GetDefaultFieldTier)
            .Take(DefaultSummaryFieldCount)
            .ToArray();
    }

    private static int GetDefaultFieldTier(string field)
    {
        var exact = Array.FindIndex(PrimaryFieldNames, name => name.Equals(field, StringComparison.OrdinalIgnoreCase));
        if (exact >= 0)
        {
            return exact;
        }

        var tier = PrimaryFieldNames.Length;
        if (HasSuffix(field, DescriptiveSuffixes))
        {
            return tier;
        }

        return HasSuffix(field, ReferenceSuffixes) ? tier + 2 : tier + 1;
    }

    private static bool HasSuffix(string field, string[] suffixes) =>
        suffixes.Any(suffix => field.Length > suffix.Length && field.EndsWith(suffix, StringComparison.Ordinal));
    private static string Combine(string path, string key) => path.Length == 0 ? key : $"{path}.{key}";

    private static CommandLineUsageException UnknownFields(IEnumerable<string> unknown, IEnumerable<string> available) =>
        new($"Unknown output field(s): {string.Join(", ", unknown)}. Available fields: {string.Join(", ", available.OrderBy(static field => field, StringComparer.Ordinal))}.");

    private sealed class ProjectionContext
    {
        private ProjectionContext()
        {
        }

        public required bool IncludeFullValues { get; init; }

        public required int StringLengthLimit { get; init; }

        public Dictionary<JsonArray, string[]> Selections { get; } = new();

        public HashSet<string> AddressedPaths { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<JsonObject, string[]> ObjectSelections { get; } = new();

        public bool WasTruncated { get; set; }

        public string? ColumnsNote { get; set; }

        public static ProjectionContext Create(JsonNode? root, IReadOnlyCollection<string>? requestedFields, bool includeFullValues, int stringLengthLimit)
        {
            var context = new ProjectionContext
            {
                IncludeFullValues = includeFullValues,
                StringLengthLimit = stringLengthLimit,
            };

            if (requestedFields is { Count: > 0 } && root is JsonArray or JsonObject)
            {
                context.Resolve(root!, requestedFields);
            }

            return context;
        }

        private void Resolve(JsonNode root, IReadOnlyCollection<string> requestedFields)
        {
            var collections = new List<(string Path, JsonArray Array)>();
            CollectArrays(root, root is JsonArray ? RootArrayPath : string.Empty, collections);

            var plain = new List<string>();
            var dotted = new List<(string Prefix, List<string> Names)>();
            foreach (var field in requestedFields)
            {
                var separator = field.LastIndexOf('.');
                if (separator < 0)
                {
                    plain.Add(field);
                    continue;
                }

                var prefix = field[..separator];
                var group = dotted.Find(entry => entry.Prefix.Equals(prefix, StringComparison.OrdinalIgnoreCase));
                if (group.Names is null)
                {
                    group = (prefix, []);
                    dotted.Add(group);
                }

                group.Names.Add(field[(separator + 1)..]);
            }

            if (plain.Count > 0)
            {
                var primary = root as JsonArray ?? FindPrimaryCollection(root);
                if (primary is not null)
                {
                    Select([primary], plain, collections);
                }
                else
                {
                    SelectObjectProperties((JsonObject)root, plain);
                }
            }

            foreach (var (prefix, names) in dotted)
            {
                var matches = collections
                    .Where(collection => collection.Path.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                        collection.Path.EndsWith($".{prefix}", StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (matches.Length == 0)
                {
                    var objects = new List<(string Path, JsonObject Object)>();
                    CollectObjects(root, string.Empty, objects);
                    var objectMatches = objects
                        .Where(candidate => candidate.Path.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                            candidate.Path.EndsWith($".{prefix}", StringComparison.OrdinalIgnoreCase))
                        .ToArray();
                    if (objectMatches.Length > 0)
                    {
                        foreach (var match in objectMatches)
                        {
                            SelectProperties(match.Object, names);
                        }

                        continue;
                    }

                    var available = collections
                        .Where(static collection => collection.Array.Count == 0 || collection.Array.Any(static item => item is JsonObject))
                        .Select(static collection => collection.Path)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    var message = available.Length == 0
                        ? $"Unknown output collection path: {prefix}. The result has no lists of objects."
                        : $"Unknown output collection path: {prefix}. Available collection paths: {string.Join(", ", available)}.";
                    if (objects.Count > 0)
                    {
                        message += $" Available object paths: {string.Join(", ", objects.Select(static candidate => candidate.Path))}.";
                    }

                    throw new CommandLineUsageException(message);
                }

                Select(matches.Select(static match => match.Array).ToArray(), names, collections);
            }
        }

        private void Select(IReadOnlyCollection<JsonArray> arrays, IReadOnlyCollection<string> names, List<(string Path, JsonArray Array)> collections)
        {
            var populated = arrays.Where(static array => array.Count > 0).ToArray();
            if (populated.Any(static array => array.Any(static item => item is not JsonObject)))
            {
                throw new CommandLineUsageException("The --fields flag only applies to list results made up of objects.");
            }

            var available = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in populated.SelectMany(static array => array.OfType<JsonObject>()).SelectMany(static item => item))
            {
                if (!available.ContainsKey(property.Key))
                {
                    available.Add(property.Key, property.Key);
                }
            }

            var unknown = populated.Length == 0 ? [] : names.Where(name => !available.ContainsKey(name)).ToArray();
            if (unknown.Length > 0)
            {
                throw UnknownFields(unknown, available.Values);
            }

            foreach (var array in arrays)
            {
                Selections.TryGetValue(array, out var existing);
                var merged = (existing ?? [])
                    .Concat(names.Select(name => available.TryGetValue(name, out var canonical) ? canonical : name))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                Selections[array] = merged;
                var path = collections.First(collection => ReferenceEquals(collection.Array, array)).Path;
                for (var current = path; current.Length > 0; current = current.Contains('.') ? current[..current.LastIndexOf('.')] : string.Empty)
                {
                    AddressedPaths.Add(current);
                }
            }
        }

        private void SelectObjectProperties(JsonObject root, IReadOnlyCollection<string> names)
        {
            var main = FindMainObject(root);
            if (main is null)
            {
                SelectProperties(root, names);
                return;
            }

            var mainNames = new List<string>();
            var rootNames = new List<string>();
            var unknown = new List<string>();
            foreach (var name in names)
            {
                if (main.Value.Object.Any(property => property.Key.Equals(name, StringComparison.OrdinalIgnoreCase)))
                {
                    mainNames.Add(name);
                }
                else if (root.Any(property => property.Key.Equals(name, StringComparison.OrdinalIgnoreCase)))
                {
                    rootNames.Add(name);
                }
                else
                {
                    unknown.Add(name);
                }
            }

            if (unknown.Count > 0)
            {
                throw UnknownFields(unknown, main.Value.Object.Select(static property => property.Key));
            }

            if (mainNames.Count > 0)
            {
                SelectProperties(main.Value.Object, mainNames);
            }

            if (rootNames.Count > 0)
            {
                SelectProperties(root, mainNames.Count > 0 ? [.. rootNames, main.Value.Key] : rootNames);
            }
        }

        private void SelectProperties(JsonObject target, IReadOnlyCollection<string> names)
        {
            var available = target.ToDictionary(static property => property.Key, static property => property.Key, StringComparer.OrdinalIgnoreCase);
            var unknown = names.Where(name => !available.ContainsKey(name)).ToArray();
            if (unknown.Length > 0)
            {
                throw UnknownFields(unknown, available.Values);
            }

            var merged = (ObjectSelections.TryGetValue(target, out var existing) ? existing : [])
                .Concat(names.Select(name => available[name]))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            ObjectSelections[target] = merged;
        }

        private static (string Key, JsonObject Object)? FindMainObject(JsonObject root)
        {
            foreach (var property in root)
            {
                if (property.Value is JsonObject candidate && MainObjectNames.Contains(property.Key, StringComparer.OrdinalIgnoreCase))
                {
                    return (property.Key, candidate);
                }
            }

            return null;
        }

        private static void CollectObjects(JsonNode? node, string path, List<(string Path, JsonObject Object)> objects)
        {
            if (node is not JsonObject objectNode)
            {
                return;
            }

            if (path.Length > 0)
            {
                objects.Add((path, objectNode));
            }

            foreach (var property in objectNode)
            {
                CollectObjects(property.Value, Combine(path, property.Key), objects);
            }
        }
        private static void CollectArrays(JsonNode? node, string path, List<(string Path, JsonArray Array)> collections)
        {
            if (node is JsonArray array)
            {
                collections.Add((path, array));
                foreach (var item in array)
                {
                    CollectArrays(item, path, collections);
                }
            }
            else if (node is JsonObject objectNode)
            {
                foreach (var property in objectNode)
                {
                    CollectArrays(property.Value, Combine(path, property.Key), collections);
                }
            }
        }

        private static JsonArray? FindPrimaryCollection(JsonNode root)
        {
            JsonArray? firstEmpty = null;
            var queue = new Queue<JsonNode>();
            queue.Enqueue(root);
            while (queue.Count > 0)
            {
                if (queue.Dequeue() is not JsonObject current)
                {
                    continue;
                }

                foreach (var property in current)
                {
                    if (property.Value is JsonArray array && array.Any(static item => item is JsonObject))
                    {
                        return array;
                    }

                    if (property.Value is JsonArray { Count: 0 } emptyArray)
                    {
                        if (IsListResponseShape(current, property.Key))
                        {
                            firstEmpty ??= emptyArray;
                        }
                    }
                    else if (property.Value is JsonObject child)
                    {
                        queue.Enqueue(child);
                    }
                }
            }

            return firstEmpty;
        }

        private static bool IsListResponseShape(JsonObject parent, string listName) =>
            ListPropertyNames.Contains(listName, StringComparer.OrdinalIgnoreCase) ||
            parent.Any(property => PagingPropertyNames.Contains(property.Key, StringComparer.OrdinalIgnoreCase));
    }
    private static bool IsScalar(JsonNode? value) => value is null or JsonValue;
}
