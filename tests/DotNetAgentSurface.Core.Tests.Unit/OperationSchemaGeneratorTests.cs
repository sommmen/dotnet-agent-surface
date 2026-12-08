using System.Text.Json;
using Newtonsoft.Json.Linq;

namespace DotNetAgentSurface.Core.Tests.Unit;

public sealed class OperationSchemaGeneratorTests
{
    private static JsonElement Generate(Type type) =>
        new OperationSchemaGenerator().GenerateInputSchema(OperationCatalog.Discover(type).Operations.Single()).RootElement.Clone();

    [Fact]
    public void GenerateInputSchema_is_stable_and_excludes_ambient_parameters()
    {
        var schema = Generate(typeof(SchemaOperations));
        var properties = schema.GetProperty("properties");

        Assert.Equal("object", schema.GetProperty("type").GetString());
        Assert.Equal("integer", properties.GetProperty("count").GetProperty("type").GetString());
        Assert.Equal("string", properties.GetProperty("title").GetProperty("type").GetString());
        Assert.Equal("array", properties.GetProperty("tags").GetProperty("type").GetString());
        Assert.Equal("object", properties.GetProperty("settings").GetProperty("type").GetString());
        Assert.False(properties.TryGetProperty("cancellationToken", out _));
        Assert.False(properties.TryGetProperty("operationContext", out _));
        Assert.False(properties.TryGetProperty("progress", out _));
        Assert.False(properties.TryGetProperty("services", out _));
    }

    [Fact]
    public void GenerateInputSchema_uses_json_schema_nullability_and_web_property_names()
    {
        var properties = Generate(typeof(SchemaOperations)).GetProperty("properties");

        Assert.Equal(["string", "null"], properties.GetProperty("name").GetProperty("type").EnumerateArray().Select(item => item.GetString()));
        var settings = properties.GetProperty("settings").GetProperty("properties");
        Assert.True(settings.TryGetProperty("label", out _));
        Assert.Equal(["string", "null"], settings.GetProperty("notes").GetProperty("type").EnumerateArray().Select(item => item.GetString()));
    }

    [Fact]
    public void GenerateInputSchema_covers_collections_dictionaries_json_elements_and_defaults()
    {
        var properties = Generate(typeof(WideOperations)).GetProperty("properties");

        Assert.Equal("array", properties.GetProperty("list").GetProperty("type").GetString());
        Assert.Equal("array", properties.GetProperty("readOnlyList").GetProperty("type").GetString());
        Assert.Equal("array", properties.GetProperty("set").GetProperty("type").GetString());
        var map = properties.GetProperty("map");
        Assert.Equal("object", map.GetProperty("type").GetString());
        Assert.Equal("string", properties.GetProperty("duration").GetProperty("type").GetString());
        Assert.Equal(5, properties.GetProperty("limit").GetProperty("default").GetInt32());
    }

    [Fact]
    public void GenerateInputSchema_prefers_parameter_description_attribute()
    {
        var properties = Generate(typeof(WideOperations)).GetProperty("properties");

        Assert.Equal("The limit", properties.GetProperty("limit").GetProperty("description").GetString());
    }

    [Fact]
    public void Parameter_IsRequired_matches_the_schema_required_list()
    {
        var operation = OperationCatalog.Discover(typeof(RequiredOperations)).Operations.Single();
        var schema = Generate(typeof(RequiredOperations));
        var required = schema.GetProperty("required").EnumerateArray().Select(static item => item.GetString()).Order().ToArray();

        Assert.Equal(required, operation.Parameters.Where(static parameter => parameter.IsRequired).Select(static parameter => parameter.Name).Order().ToArray());
        Assert.Equal(["a", "b", "c", "d"], required);
    }

    private sealed class RequiredOperations
    {
        [AgentOperation("required", "Required parameters")]
        public void Required(string a, string? b, int c, int? d, int e = 1, string? f = null, string g = "x", CancellationToken cancellationToken = default)
        {
        }
    }

    [Fact]
    public void GenerateInputSchema_uses_the_model_schema_for_parameters_with_a_schema_type()
    {
        var operation = new OperationCatalogBuilder()
            .Add("probe", "Probe", (JsonElement? body, int count) => 1, options => options.ParameterSchemaTypes["body"] = typeof(BodyModel))
            .Build().Operations.Single();

        var schema = new OperationSchemaGenerator().GenerateInputSchema(operation).RootElement;

        var body = schema.GetProperty("properties").GetProperty("body");
        Assert.True(body.GetProperty("properties").TryGetProperty("displayName", out _));
        Assert.True(body.GetProperty("properties").TryGetProperty("code", out _));
        Assert.Equal(["body", "count"], schema.GetProperty("required").EnumerateArray().Select(item => item.GetString()));
    }

    private sealed record BodyModel(string DisplayName, int Code);

    [Fact]
    public void GenerateInputSchema_handles_a_cyclic_schema_type_and_a_cyclic_parameter()
    {
        var viaSchemaType = new OperationCatalogBuilder()
            .Add("probe", "Probe", (JsonElement? body) => 1, options => options.ParameterSchemaTypes["body"] = typeof(CyclicA))
            .Build().Operations.Single();
        var viaParameter = new OperationCatalogBuilder()
            .Add("probe", "Probe", (CyclicA body, int count) => 1)
            .Build().Operations.Single();

        foreach (var operation in new[] { viaSchemaType, viaParameter })
        {
            var schema = new OperationSchemaGenerator().GenerateInputSchema(operation).RootElement;
            var text = schema.GetRawText();

            Assert.Equal("object", schema.GetProperty("type").GetString());
            Assert.True(text.Length < 10_000, text);
            Assert.True(text.Contains("$ref", StringComparison.Ordinal) || text.Contains("{}", StringComparison.Ordinal), text);
            Assert.True(MaxNesting(schema) <= 20, text);
            AssertReferencesResolve(schema, schema);
        }
    }

    [Fact]
    public void GenerateInputSchema_prunes_a_model_deeper_than_the_serializer_depth_limit()
    {
        var viaSchemaType = new OperationCatalogBuilder()
            .Add("probe", "Probe", (JsonElement? body, int count) => 1, options => options.ParameterSchemaTypes["body"] = typeof(DeepChain.L0))
            .Build().Operations.Single();
        var viaParameter = new OperationCatalogBuilder()
            .Add("probe", "Probe", (DeepChain.L0 body, int count) => 1)
            .Build().Operations.Single();

        foreach (var operation in new[] { viaSchemaType, viaParameter })
        {
            var schema = new OperationSchemaGenerator().GenerateInputSchema(operation).RootElement;
            var text = schema.GetRawText();

            Assert.Equal("integer", schema.GetProperty("properties").GetProperty("count").GetProperty("type").GetString());
            Assert.True(schema.GetProperty("properties").TryGetProperty("body", out _), text);
            Assert.True(MaxNesting(schema) < 40, $"nesting {MaxNesting(schema)}");
            Assert.Contains("{}", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void GenerateInputSchema_keeps_the_other_parameters_when_one_is_too_deep_to_describe()
    {
        var operation = new OperationCatalogBuilder()
            .Add("probe", "Probe", (DeepChain.L0 deep, CyclicA cyclic, string name) => 1)
            .Build().Operations.Single();

        var properties = new OperationSchemaGenerator().GenerateInputSchema(operation).RootElement.GetProperty("properties");

        Assert.Equal("string", properties.GetProperty("name").GetProperty("type").GetString());
        Assert.True(properties.TryGetProperty("deep", out _));
        Assert.True(properties.TryGetProperty("cyclic", out _));
    }

    [Fact]
    public void GenerateInputSchema_describes_a_json_dom_parameter_as_any_json_without_its_clr_members()
    {
        var viaParameter = new OperationCatalogBuilder()
            .Add("probe", "Probe", (JObject body, JToken token, int count) => 1)
            .Build().Operations.Single();
        var viaSchemaType = new OperationCatalogBuilder()
            .Add("probe", "Probe", (JsonElement? body, int count) => 1, options => options.ParameterSchemaTypes["body"] = typeof(JObject))
            .Build().Operations.Single();

        foreach (var operation in new[] { viaParameter, viaSchemaType })
        {
            var schema = new OperationSchemaGenerator().GenerateInputSchema(operation).RootElement;
            var body = schema.GetProperty("properties").GetProperty("body");

            Assert.False(body.TryGetProperty("properties", out _), schema.GetRawText());
            Assert.False(body.TryGetProperty("type", out _), schema.GetRawText());
            Assert.DoesNotContain("hasValues", schema.GetRawText(), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(["body", "count"], schema.GetProperty("required").EnumerateArray().Select(item => item.GetString()).Where(name => name is "body" or "count"));
        }
    }

    [Fact]
    public void GenerateInputSchema_keeps_a_json_dom_parameter_description()
    {
        var operation = new OperationCatalogBuilder()
            .Add("probe", "Probe", ([System.ComponentModel.Description("The patch document")] JObject body) => 1)
            .Build().Operations.Single();

        var body = new OperationSchemaGenerator().GenerateInputSchema(operation).RootElement.GetProperty("properties").GetProperty("body");

        Assert.Equal("The patch document", body.GetProperty("description").GetString());
    }

    [Fact]
    public void GenerateInputSchema_degrades_cyclic_expanded_members()
    {
        var operation = new OperationCatalogBuilder()
            .Add("probe", "Probe", (ExpandedOptions options, int count) => 1, registration => registration.ExpandedParameters.Add("options"))
            .Build().Operations.Single();

        var properties = new OperationSchemaGenerator().GenerateInputSchema(operation).RootElement.GetProperty("properties");

        Assert.True(properties.TryGetProperty("cyclic", out _));
        Assert.True(properties.TryGetProperty("deep", out _));
        Assert.Equal("integer", properties.GetProperty("count").GetProperty("type").GetString());
    }

    [Fact]
    public void GenerateTypeSchema_describes_a_model_with_camel_case_properties_and_the_description()
    {
        using var document = new OperationSchemaGenerator().GenerateTypeSchema(typeof(SimpleModel), "A simple model");
        var schema = document.RootElement;

        Assert.Equal("object", schema.GetProperty("type").GetString());
        Assert.Equal("A simple model", schema.GetProperty("description").GetString());
        Assert.Equal("string", schema.GetProperty("properties").GetProperty("displayName").GetProperty("type").GetString());
        Assert.Equal("integer", schema.GetProperty("properties").GetProperty("itemCount").GetProperty("type").GetString());
    }

    [Fact]
    public void GenerateTypeSchema_keeps_a_cyclic_model_finite_with_resolvable_references()
    {
        using var document = new OperationSchemaGenerator().GenerateTypeSchema(typeof(CyclicA));
        var schema = document.RootElement;
        var text = schema.GetRawText();

        Assert.True(text.Contains("$ref", StringComparison.Ordinal) || text.Contains("{}", StringComparison.Ordinal), text);
        Assert.True(MaxNesting(schema) < 40, $"nesting {MaxNesting(schema)}");
        AssertReferencesResolve(schema, schema);
    }

    [Fact]
    public void GenerateTypeSchema_prunes_a_model_deeper_than_the_serializer_depth_limit()
    {
        using var document = new OperationSchemaGenerator().GenerateTypeSchema(typeof(DeepChain.L0));
        var schema = document.RootElement;

        Assert.True(MaxNesting(schema) < 40, $"nesting {MaxNesting(schema)}");
        Assert.Contains("{}", schema.GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(typeof(JObject))]
    [InlineData(typeof(JToken))]
    [InlineData(typeof(JsonElement))]
    [InlineData(typeof(JsonDocument))]
    public void GenerateTypeSchema_describes_a_json_dom_type_as_any_json_without_its_clr_members(Type type)
    {
        using var document = new OperationSchemaGenerator().GenerateTypeSchema(type, "Any JSON");
        var schema = document.RootElement;

        Assert.False(schema.TryGetProperty("properties", out _), schema.GetRawText());
        Assert.False(schema.TryGetProperty("type", out _), schema.GetRawText());
        Assert.Equal("Any JSON", schema.GetProperty("description").GetString());
    }

    [Theory]
    [InlineData(typeof(void))]
    [InlineData(typeof(int*))]
    [InlineData(typeof(List<>))]
    [InlineData(typeof(Span<int>))]
    [InlineData(typeof(Action))]
    [InlineData(typeof(Type))]
    public void GenerateTypeSchema_never_throws_and_returns_a_json_object(Type type)
    {
        using var document = new OperationSchemaGenerator().GenerateTypeSchema(type, "Fallback");

        Assert.Equal(JsonValueKind.Object, document.RootElement.ValueKind);
    }

    [Fact]
    public void GenerateTypeSchema_rejects_a_null_type()
    {
        Assert.Throws<ArgumentNullException>(() => new OperationSchemaGenerator().GenerateTypeSchema(null!));
    }

    public sealed class SimpleModel
    {
        public string DisplayName { get; set; } = string.Empty;

        public int ItemCount { get; set; }
    }
    private static void AssertReferencesResolve(JsonElement root, JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in node.EnumerateObject())
            {
                if (property.NameEquals("$ref"))
                {
                    var target = root;
                    foreach (var segment in property.Value.GetString()!.TrimStart('#').Split('/', StringSplitOptions.RemoveEmptyEntries))
                    {
                        Assert.True(target.TryGetProperty(segment.Replace("~1", "/").Replace("~0", "~"), out target), $"unresolved {property.Value.GetString()}");
                    }
                }
                else
                {
                    AssertReferencesResolve(root, property.Value);
                }
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in node.EnumerateArray())
            {
                AssertReferencesResolve(root, item);
            }
        }
    }

    private static int MaxNesting(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => 1 + element.EnumerateObject().Select(property => MaxNesting(property.Value)).DefaultIfEmpty(0).Max(),
        JsonValueKind.Array => 1 + element.EnumerateArray().Select(MaxNesting).DefaultIfEmpty(0).Max(),
        _ => 0,
    };

    public sealed record ExpandedOptions(CyclicA Cyclic, DeepChain.L0 Deep);

    public sealed class CyclicA
    {
        public CyclicB? B { get; set; }
    }

    public sealed class CyclicB
    {
        public CyclicA? A { get; set; }
    }

    public static class DeepChain
    {
        public sealed class L0 { public L1? Next { get; set; } }
        public sealed class L1 { public L2? Next { get; set; } }
        public sealed class L2 { public L3? Next { get; set; } }
        public sealed class L3 { public L4? Next { get; set; } }
        public sealed class L4 { public L5? Next { get; set; } }
        public sealed class L5 { public L6? Next { get; set; } }
        public sealed class L6 { public L7? Next { get; set; } }
        public sealed class L7 { public L8? Next { get; set; } }
        public sealed class L8 { public L9? Next { get; set; } }
        public sealed class L9 { public L10? Next { get; set; } }
        public sealed class L10 { public L11? Next { get; set; } }
        public sealed class L11 { public L12? Next { get; set; } }
        public sealed class L12 { public L13? Next { get; set; } }
        public sealed class L13 { public L14? Next { get; set; } }
        public sealed class L14 { public L15? Next { get; set; } }
        public sealed class L15 { public L16? Next { get; set; } }
        public sealed class L16 { public L17? Next { get; set; } }
        public sealed class L17 { public L18? Next { get; set; } }
        public sealed class L18 { public L19? Next { get; set; } }
        public sealed class L19 { public L20? Next { get; set; } }
        public sealed class L20 { public L21? Next { get; set; } }
        public sealed class L21 { public L22? Next { get; set; } }
        public sealed class L22 { public L23? Next { get; set; } }
        public sealed class L23 { public L24? Next { get; set; } }
        public sealed class L24 { public L25? Next { get; set; } }
        public sealed class L25 { public L26? Next { get; set; } }
        public sealed class L26 { public L27? Next { get; set; } }
        public sealed class L27 { public L28? Next { get; set; } }
        public sealed class L28 { public L29? Next { get; set; } }
        public sealed class L29 { public L30? Next { get; set; } }
        public sealed class L30 { public L31? Next { get; set; } }
        public sealed class L31 { public L32? Next { get; set; } }
        public sealed class L32 { public L33? Next { get; set; } }
        public sealed class L33 { public L34? Next { get; set; } }
        public sealed class L34 { public L35? Next { get; set; } }
        public sealed class L35 { public L36? Next { get; set; } }
        public sealed class L36 { public L37? Next { get; set; } }
        public sealed class L37 { public L38? Next { get; set; } }
        public sealed class L38 { public L39? Next { get; set; } }
        public sealed class L39 { public L40? Next { get; set; } }
        public sealed class L40 { public L41? Next { get; set; } }
        public sealed class L41 { public L42? Next { get; set; } }
        public sealed class L42 { public L43? Next { get; set; } }
        public sealed class L43 { public L44? Next { get; set; } }
        public sealed class L44 { public L45? Next { get; set; } }
        public sealed class L45 { public L46? Next { get; set; } }
        public sealed class L46 { public L47? Next { get; set; } }
        public sealed class L47 { public L48? Next { get; set; } }
        public sealed class L48 { public L49? Next { get; set; } }
        public sealed class L49 { public L50? Next { get; set; } }
        public sealed class L50 { public L51? Next { get; set; } }
        public sealed class L51 { public L52? Next { get; set; } }
        public sealed class L52 { public L53? Next { get; set; } }
        public sealed class L53 { public L54? Next { get; set; } }
        public sealed class L54 { public L55? Next { get; set; } }
        public sealed class L55 { public L56? Next { get; set; } }
        public sealed class L56 { public L57? Next { get; set; } }
        public sealed class L57 { public L58? Next { get; set; } }
        public sealed class L58 { public L59? Next { get; set; } }
        public sealed class L59 { public L60? Next { get; set; } }
        public sealed class L60 { public L61? Next { get; set; } }
        public sealed class L61 { public L62? Next { get; set; } }
        public sealed class L62 { public L63? Next { get; set; } }
        public sealed class L63 { public L64? Next { get; set; } }
        public sealed class L64 { public L65? Next { get; set; } }
        public sealed class L65 { public L66? Next { get; set; } }
        public sealed class L66 { public L67? Next { get; set; } }
        public sealed class L67 { public L68? Next { get; set; } }
        public sealed class L68 { public L69? Next { get; set; } }
        public sealed class L69 { public L70? Next { get; set; } }
        public sealed class L70 { public string? Next { get; set; } }
    }

    private sealed class SchemaOperations
    {
        [AgentOperation("schema", "Creates a schema")]
        public void Schema(
            int count,
            string title,
            string? name,
            IEnumerable<string> tags,
            SchemaSettings settings,
            IOperationContext operationContext,
            IOperationProgress progress,
            IServiceProvider services,
            CancellationToken cancellationToken)
        {
        }
    }

    private sealed class WideOperations
    {
        [AgentOperation("wide", "Wide types")]
        public void Wide(
            List<string> list,
            IReadOnlyList<int> readOnlyList,
            HashSet<string> set,
            Dictionary<string, JsonElement> map,
            TimeSpan duration,
            [System.ComponentModel.Description("The limit")] int limit = 5)
        {
        }
    }

    private sealed record SchemaSettings(string Label, string? Notes);
}
