using System.Text.Json;
using System.Text.Json.Nodes;
using Newtonsoft.Json.Linq;

namespace DotNetAgentSurface.Core.Tests.Unit;

public sealed class OperationTypeNamesTests
{
    public static TheoryData<Type, string> Cases => new()
    {
        { typeof(int), "int" },
        { typeof(int?), "int?" },
        { typeof(string), "string" },
        { typeof(bool), "bool" },
        { typeof(object), "object" },
        { typeof(Guid), "Guid" },
        { typeof(List<int>), "int[]" },
        { typeof(IReadOnlyList<Guid?>), "Guid?[]" },
        { typeof(int[]), "int[]" },
        { typeof(Dictionary<string, int>), "Dictionary<string, int>" },
        { typeof(IReadOnlyDictionary<string, List<int>>), "Dictionary<string, int[]>" },
        { typeof(KeyValuePair<string, List<int>>), "KeyValuePair<string, int[]>" },
        { typeof(JsonElement), "json" },
        { typeof(JsonElement?), "json" },
        { typeof(JsonNode), "json" },
        { typeof(JsonObject), "json" },
        { typeof(JsonArray), "json" },
        { typeof(JsonDocument), "json" },
        { typeof(JObject), "json" },
        { typeof(JToken), "json" },
        { typeof(JArray), "json" },
        { typeof(JValue), "json" },
        { typeof(Nested), "Nested" },
        { typeof(List<Nested>), "Nested[]" },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Format_renders_csharp_names_without_backticks(Type type, string expected)
    {
        var name = OperationTypeNames.Format(type);

        Assert.Equal(expected, name);
        Assert.DoesNotContain('`', name);
    }

    [Fact]
    public void Format_parameter_uses_the_schema_type_when_set()
    {
        var operation = new OperationCatalogBuilder()
            .Add("probe", "Probe", (JsonElement? body, JsonElement? filter, int count) => 1, options =>
            {
                options.ParameterSchemaTypes["body"] = typeof(Nested);
                options.ParameterSchemaTypes["filter"] = typeof(List<Nested>);
            })
            .Build().Operations.Single();

        Assert.Equal("json (Nested)", OperationTypeNames.Format(operation.Parameters.Single(parameter => parameter.Name == "body")));
        Assert.Equal("json (Nested[])", OperationTypeNames.Format(operation.Parameters.Single(parameter => parameter.Name == "filter")));
        Assert.Equal("int", OperationTypeNames.Format(operation.Parameters.Single(parameter => parameter.Name == "count")));
    }

    [Fact]
    public void ParameterSchemaTypes_rejects_a_key_that_names_no_parameter()
    {
        var builder = new OperationCatalogBuilder();

        Assert.Throws<OperationCatalogException>(() => builder.Add("probe", "Probe", (JsonElement? body) => 1, options =>
            options.ParameterSchemaTypes["missing"] = typeof(Nested)));
    }

    [Theory]
    [InlineData(typeof(JsonElement), true)]
    [InlineData(typeof(JsonNode), true)]
    [InlineData(typeof(JsonObject), true)]
    [InlineData(typeof(JsonArray), true)]
    [InlineData(typeof(JsonDocument), true)]
    [InlineData(typeof(JToken), true)]
    [InlineData(typeof(JContainer), true)]
    [InlineData(typeof(JObject), true)]
    [InlineData(typeof(JArray), true)]
    [InlineData(typeof(JValue), true)]
    [InlineData(typeof(JProperty), true)]
    [InlineData(typeof(JRaw), true)]
    [InlineData(typeof(JConstructor), true)]
    [InlineData(typeof(string), false)]
    [InlineData(typeof(object), false)]
    [InlineData(typeof(Nested), false)]
    [InlineData(typeof(Dictionary<string, object>), false)]
    [InlineData(typeof(List<JToken>), false)]
    public void IsJsonDocumentType_recognizes_json_dom_types(Type type, bool expected) =>
        Assert.Equal(expected, OperationTypeNames.IsJsonDocumentType(type));

    [Fact]
    public void IsJsonDocumentType_sees_through_nullable() =>
        Assert.True(OperationTypeNames.IsJsonDocumentType(typeof(JsonElement?)));

    [Theory]
    [InlineData(typeof(FakeToken))]
    [InlineData(typeof(FakeObject))]
    [InlineData(typeof(SelfSequence))]
    [InlineData(typeof(Dictionary<string, FakeObject>))]
    [InlineData(typeof(Recursive<Recursive<Recursive<Recursive<Recursive<Recursive<Recursive<Recursive<Recursive<Recursive<int>>>>>>>>>>))]
    public void Format_terminates_for_self_referencing_types(Type type)
    {
        var name = OperationTypeNames.Format(type);

        Assert.False(string.IsNullOrWhiteSpace(name));
        Assert.DoesNotContain('`', name);
    }

    [Fact]
    public void Format_renders_a_recursive_json_like_dictionary_as_json_leaves() =>
        Assert.Equal("Dictionary<string, json[]>", OperationTypeNames.Format(typeof(FakeObject)));

    private sealed class Nested
    {
    }

    private class FakeToken : IEnumerable<FakeToken>
    {
        public IEnumerator<FakeToken> GetEnumerator() => Enumerable.Empty<FakeToken>().GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class FakeObject : FakeToken, IDictionary<string, FakeToken>
    {
        private readonly Dictionary<string, FakeToken> _items = [];

        public FakeToken this[string key] { get => _items[key]; set => _items[key] = value; }

        public ICollection<string> Keys => _items.Keys;

        public ICollection<FakeToken> Values => _items.Values;

        public int Count => _items.Count;

        public bool IsReadOnly => false;

        public void Add(string key, FakeToken value) => _items.Add(key, value);

        public void Add(KeyValuePair<string, FakeToken> item) => _items.Add(item.Key, item.Value);

        public void Clear() => _items.Clear();

        public bool Contains(KeyValuePair<string, FakeToken> item) => _items.Contains(item);

        public bool ContainsKey(string key) => _items.ContainsKey(key);

        public void CopyTo(KeyValuePair<string, FakeToken>[] array, int arrayIndex) => ((ICollection<KeyValuePair<string, FakeToken>>)_items).CopyTo(array, arrayIndex);

        public bool Remove(string key) => _items.Remove(key);

        public bool Remove(KeyValuePair<string, FakeToken> item) => ((ICollection<KeyValuePair<string, FakeToken>>)_items).Remove(item);

        public bool TryGetValue(string key, out FakeToken value) => _items.TryGetValue(key, out value!);

        IEnumerator<KeyValuePair<string, FakeToken>> IEnumerable<KeyValuePair<string, FakeToken>>.GetEnumerator() => _items.GetEnumerator();
    }

    private sealed class SelfSequence : List<SelfSequence>
    {
    }

    private sealed class Recursive<T> : List<Recursive<T>>
    {
    }
}
