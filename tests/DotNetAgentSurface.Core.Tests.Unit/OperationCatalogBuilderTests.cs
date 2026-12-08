using System.Text.Json;

namespace DotNetAgentSurface.Core.Tests.Unit;

public sealed class OperationCatalogBuilderTests
{
    [Fact]
    public async Task Add_registers_a_delegate_based_operation_invokable_end_to_end()
    {
        var catalog = new OperationCatalogBuilder()
            .Add("double", "Doubles a number", Double)
            .Build();

        var operation = Assert.Single(catalog.Operations);
        Assert.Equal("double", operation.Name);
        Assert.True(operation.Method.IsStatic);

        var invoker = new OperationInvoker(new SingleServiceProvider(new object()));
        var inputs = new Dictionary<string, JsonElement> { ["value"] = JsonDocument.Parse("21").RootElement.Clone() };

        var result = await invoker.InvokeAsync(operation, inputs, TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded);
        Assert.Equal(42, result.Value);
    }

    [Fact]
    public void Surfaces_default_to_all_and_can_be_restricted_by_registration_option()
    {
        var catalog = new OperationCatalogBuilder()
            .Add("everywhere", "Both surfaces", () => "x")
            .Add("mcp-only", "MCP only", () => "x", options => options.Surfaces = AgentSurfaces.Mcp)
            .Add("cli-only", "CLI only", () => "x", options => options.Surfaces = AgentSurfaces.Cli)
            .Build();

        Assert.Equal(["cli-only", "everywhere"], catalog.ForSurface(AgentSurface.Cli).Operations.Select(operation => operation.Name));
        Assert.Equal(["everywhere", "mcp-only"], catalog.ForSurface(AgentSurface.Mcp).Operations.Select(operation => operation.Name));
    }

    [Fact]
    public async Task Add_invokes_capturing_lambda_without_service_registration()
    {
        var message = "captured";
        var catalog = new OperationCatalogBuilder()
            .Add("capture", "Returns a captured value", () => message)
            .Build();
        var invoker = new OperationInvoker(new SingleServiceProvider(new object()));

        var result = await invoker.InvokeAsync(Assert.Single(catalog.Operations), cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded);
        Assert.Equal("captured", result.Value);
    }

    [Fact]
    public async Task Add_retains_bound_delegate_targets_for_multiple_operations()
    {
        var first = new RecordingOperation("first");
        var second = new RecordingOperation("second");
        var catalog = new OperationCatalogBuilder()
            .Add("first", "Records the first invocation", first.Record)
            .Add("second", "Records the second invocation", second.Record)
            .Build();
        var invoker = new OperationInvoker(new SingleServiceProvider(new object()));

        var results = await Task.WhenAll(catalog.Operations.Select(operation => invoker.InvokeAsync(operation).AsTask()));

        Assert.All(results, static result => Assert.True(result.Succeeded));
        Assert.Equal(1, first.InvocationCount);
        Assert.Equal(1, second.InvocationCount);
    }

    [Fact]
    public void Add_configures_category_safety_level_examples_and_aliases()
    {
        var catalog = new OperationCatalogBuilder()
            .Add("double", "Doubles a number", Double, options =>
            {
                options.Category = "math";
                options.SafetyLevel = AgentSafetyLevel.Confirm;
                options.Examples.Add("double --value 5");
                options.Aliases.Add("dbl");
                options.IsIdempotent = true;
            })
            .Build();

        var operation = Assert.Single(catalog.Operations);
        Assert.Equal("math", operation.Category);
        Assert.Equal(AgentSafetyLevel.Confirm, operation.SafetyLevel);
        Assert.Equal(["double --value 5"], operation.Examples);
        Assert.Equal(["dbl"], operation.Aliases);
        Assert.True(operation.IsIdempotent);
    }

    [Fact]
    public void Add_defaults_IsIdempotent_to_false()
    {
        var catalog = new OperationCatalogBuilder()
            .Add("double", "Doubles a number", Double)
            .Build();

        var operation = Assert.Single(catalog.Operations);
        Assert.False(operation.IsIdempotent);
    }

    [Fact]
    public void AddFromType_produces_equivalent_results_to_Discover()
    {
        var discovered = OperationCatalog.Discover(typeof(SampleOperations));
        var built = new OperationCatalogBuilder().AddFromType(typeof(SampleOperations)).Build();
        var builtGeneric = new OperationCatalogBuilder().AddFromType<SampleOperations>().Build();

        Assert.Equal(discovered.Operations.Select(static operation => operation.Name), built.Operations.Select(static operation => operation.Name));
        Assert.Equal(discovered.Operations.Select(static operation => operation.Name), builtGeneric.Operations.Select(static operation => operation.Name));
        Assert.Equal(discovered.Operations.Select(static operation => operation.Method), built.Operations.Select(static operation => operation.Method));
    }

    [Fact]
    public void UseDocumentation_applies_to_subsequently_added_types_only()
    {
        var source = new StubDocumentationSource(new OperationDocumentation("From documentation.", null, new Dictionary<string, string>(), null));

        var builder = new OperationCatalogBuilder()
            .AddFromType(typeof(UndocumentedOperations))
            .UseDocumentation(source)
            .AddFromType(typeof(OtherUndocumentedOperations));
        var catalog = builder.Build();

        Assert.Equal(string.Empty, catalog.Operations.Single(static operation => operation.Name == "before").Description);
        Assert.Equal("From documentation.", catalog.Operations.Single(static operation => operation.Name == "after").Description);
    }

    [Fact]
    public void UseDocumentation_throws_on_null_source()
    {
        Assert.Throws<ArgumentNullException>(() => new OperationCatalogBuilder().UseDocumentation(null!));
    }

    [Fact]
    public void UseXmlDocumentation_wires_an_xml_documentation_source_probing_the_app_base_directory()
    {
        // XmlOperationDocumentationSource.ProbeAppBaseDirectory() has no configurable directory; it always
        // reads "{AppContext.BaseDirectory}/{assembly name}.xml", so this test writes there directly.
        var id = "M:DotNetAgentSurface.Core.Tests.Unit.OperationCatalogBuilderTests.UndocumentedOperations.Before";
        var path = Path.Combine(AppContext.BaseDirectory, typeof(UndocumentedOperations).Assembly.GetName().Name + ".xml");
        var existed = File.Exists(path);
        var backup = existed ? File.ReadAllText(path) : null;
        try
        {
            File.WriteAllText(path, $"<doc><members><member name=\"{id}\"><summary>From XML.</summary></member></members></doc>");

            var catalog = new OperationCatalogBuilder()
                .UseXmlDocumentation()
                .AddFromType(typeof(UndocumentedOperations))
                .Build();

            var operation = Assert.Single(catalog.Operations);
            Assert.Equal("From XML.", operation.Description);
        }
        finally
        {
            if (existed)
            {
                File.WriteAllText(path, backup);
            }
            else
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void Build_combines_type_discovery_and_delegate_registrations()
    {
        var catalog = new OperationCatalogBuilder()
            .AddFromType(typeof(SampleOperations))
            .Add("double", "Doubles a number", Double)
            .Build();

        Assert.Equal(["alpha", "double"], catalog.Operations.Select(static operation => operation.Name));
    }

    [Fact]
    public void Build_rejects_alias_colliding_with_existing_name()
    {
        var builder = new OperationCatalogBuilder()
            .AddFromType(typeof(SampleOperations))
            .Add("clone", "Clones a value", Double, options => options.Aliases.Add("alpha"));

        var exception = Assert.Throws<OperationCatalogException>(() => builder.Build());

        Assert.Contains("collides", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Build_rejects_names_that_normalize_to_the_same_value_case_insensitively()
    {
        var builder = new OperationCatalogBuilder()
            .Add("double", "Doubles a number", Double)
            .Add("DOUBLE", "Doubles a number, again", Double);

        var exception = Assert.Throws<OperationCatalogException>(() => builder.Build());

        Assert.Contains("duplicated", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Build_rejects_aliases_that_normalize_to_the_same_value_case_insensitively()
    {
        var builder = new OperationCatalogBuilder()
            .Add("first", "First operation", Double, options => options.Aliases.Add("shared"))
            .Add("second", "Second operation", Double, options => options.Aliases.Add("SHARED"));

        var exception = Assert.Throws<OperationCatalogException>(() => builder.Build());

        Assert.Contains("collides", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("first", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("second", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Add_without_description_prefers_summary_over_fallback_and_explicit_text_over_both()
    {
        var source = new MethodDocumentationSource(("From summary.", Method(nameof(Double))));
        var catalog = new OperationCatalogBuilder()
            .UseDocumentation(source)
            .Add("documented", (Func<int, int>)Double, options => options.FallbackDescription = "Synthesized.")
            .Add("explicit", "Explicit.", Double, options => options.FallbackDescription = "Synthesized.")
            .Build();

        Assert.Equal("From summary.", catalog.Operations.Single(static operation => operation.Name == "documented").Description);
        Assert.Equal("Explicit.", catalog.Operations.Single(static operation => operation.Name == "explicit").Description);
    }

    [Fact]
    public void Add_without_description_uses_fallback_when_there_is_no_summary_or_no_documentation_source()
    {
        var withSource = new OperationCatalogBuilder()
            .UseDocumentation(new MethodDocumentationSource())
            .Add("op", (Func<int, int>)Double, options => options.FallbackDescription = "Synthesized.")
            .Build();
        var withoutSource = new OperationCatalogBuilder()
            .Add("op", (Func<int, int>)Double, options => options.FallbackDescription = "Synthesized.")
            .Build();

        Assert.Equal("Synthesized.", Assert.Single(withSource.Operations).Description);
        Assert.Equal("Synthesized.", Assert.Single(withoutSource.Operations).Description);
        Assert.Empty(withSource.DocumentationDiagnostics);
    }

    [Fact]
    public void Add_without_description_or_fallback_reports_a_diagnostic_and_fails_in_strict_mode()
    {
        var catalog = new OperationCatalogBuilder().Add("op", (Func<int, int>)Double).Build();

        Assert.Equal(string.Empty, Assert.Single(catalog.Operations).Description);
        Assert.Single(catalog.DocumentationDiagnostics);
        Assert.Throws<OperationCatalogException>(() => new OperationCatalogBuilder()
            .UseDocumentation(new MethodDocumentationSource(), new OperationDocumentationOptions { RequireDescription = true })
            .Add("op", (Func<int, int>)Double)
            .Build());
    }

    [Fact]
    public void DocumentationMethod_overrides_the_registered_method_as_the_documentation_target()
    {
        var documented = Method(nameof(Documented));
        var catalog = new OperationCatalogBuilder()
            .UseDocumentation(new MethodDocumentationSource(("From the documented method.", documented)))
            .Add("op", (Func<int, int>)Double, options => options.DocumentationMethod = documented)
            .AddMethod(documented, "method-op", options => options.FallbackDescription = "Synthesized.")
            .Build();

        Assert.All(catalog.Operations, static operation => Assert.Equal("From the documented method.", operation.Description));
    }

    private static int Documented(int value) => value;

    private static System.Reflection.MethodInfo Method(string name) =>
        typeof(OperationCatalogBuilderTests).GetMethod(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;

    private sealed class MethodDocumentationSource(params (string Summary, System.Reflection.MethodInfo Method)[] entries) : IOperationDocumentationSource
    {
        public OperationDocumentation? GetDocumentation(System.Reflection.MethodInfo method)
        {
            foreach (var (summary, documented) in entries)
            {
                if (documented == method)
                {
                    return new OperationDocumentation(summary, null, new Dictionary<string, string>(), null);
                }
            }

            return null;
        }
    }
    [Fact]
    public void PositionalParameters_surface_the_position_on_the_parameter_descriptors()
    {
        var catalog = new OperationCatalogBuilder()
            .Add("route", "Route", (string path, string? method, string[]? rest, CancellationToken cancellationToken) => path, options =>
            {
                options.PositionalParameters.AddRange(["path", "method", "rest"]);
            })
            .Build();

        var parameters = Assert.Single(catalog.Operations).Parameters;

        Assert.Equal([0, 1, 2, null], parameters.Select(parameter => parameter.Position));
    }

    [Fact]
    public void PositionalParameters_can_come_from_the_attribute_and_default_to_none()
    {
        var operations = OperationCatalog.Discover(typeof(PositionalAttributeOperations)).Operations;

        Assert.Equal([0, null], operations.Single(operation => operation.Name == "positional").Parameters.Select(parameter => parameter.Position));
        Assert.All(operations.Single(operation => operation.Name == "plain").Parameters, parameter => Assert.Null(parameter.Position));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("cancellationToken")]
    public void PositionalParameters_reject_unknown_and_ambient_names(string name)
    {
        var builder = new OperationCatalogBuilder();

        Assert.Throws<OperationCatalogException>(() => builder.Add("op", "Op", (string path, CancellationToken cancellationToken) => path, options => options.PositionalParameters.Add(name)));
    }

    [Fact]
    public void PositionalParameters_reject_a_collection_that_is_not_last_and_repeated_names()
    {
        var collectionFirst = new OperationCatalogBuilder();
        var repeated = new OperationCatalogBuilder();

        Assert.Throws<OperationCatalogException>(() => collectionFirst.Add("op", "Op", (string[] items, string path) => path, options => options.PositionalParameters.AddRange(["items", "path"])));
        Assert.Throws<OperationCatalogException>(() => repeated.Add("op", "Op", (string path) => path, options => options.PositionalParameters.AddRange(["path", "path"])));
    }
    private static int Double(int value) => value * 2;

    private sealed class RecordingOperation(string name)
    {
        public int InvocationCount { get; private set; }

        public string Record()
        {
            InvocationCount++;
            return name;
        }
    }

    private sealed class PositionalAttributeOperations
    {
        [AgentOperation("positional", "Positional", PositionalParameters = ["path"])]
        public static string Positional(string path, string? other = null) => path;

        [AgentOperation("plain", "Plain")]
        public static string Plain(string path) => path;
    }

    private sealed class SampleOperations
    {
        [AgentOperation("alpha", "Alpha operation")]
        public static void Alpha()
        {
        }
    }

    private sealed class StubDocumentationSource(OperationDocumentation documentation) : IOperationDocumentationSource
    {
        public OperationDocumentation? GetDocumentation(System.Reflection.MethodInfo method) => documentation;
    }

    private sealed class UndocumentedOperations
    {
        [AgentOperation("before")]
        public static void Before()
        {
        }
    }

    private sealed class OtherUndocumentedOperations
    {
        [AgentOperation("after")]
        public static void After()
        {
        }
    }

    private sealed class SingleServiceProvider(object service) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType.IsInstanceOfType(service) ? service : null;
    }
}
