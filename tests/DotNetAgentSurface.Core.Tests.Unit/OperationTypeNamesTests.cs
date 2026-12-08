using System.Text.Json;
using System.Text.Json.Nodes;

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

    private sealed class Nested
    {
    }
}
