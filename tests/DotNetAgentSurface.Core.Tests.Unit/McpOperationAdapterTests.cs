using System.ComponentModel;
using System.Text.Json;
using DotNetAgentSurface.CommandLine;
using DotNetAgentSurface.Mcp;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace DotNetAgentSurface.Core.Tests.Unit;

public sealed class McpOperationAdapterTests
{
    [Fact]
    public async Task GetTools_and_InvokeAsync_expose_catalog_operation()
    {
        var catalog = OperationCatalog.Discover(typeof(GreetingOperations));
        var adapter = new McpOperationAdapter(
            catalog,
            new OperationInvoker(new SingleServiceProvider(new GreetingOperations())));

        var tool = Assert.Single(adapter.GetTools(), tool => tool.Name == "greet");
        var arguments = new Dictionary<string, JsonElement>
        {
            ["name"] = JsonDocument.Parse("\"Ada\"").RootElement.Clone()
        };

        var result = await adapter.InvokeAsync("greet", arguments, TestContext.Current.CancellationToken);

        Assert.Equal("greet", tool.Name);
        Assert.Equal("Greets a person", tool.Description);
        Assert.Null(result.IsError);
        Assert.Equal("Hello, Ada!", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    [Fact]
    public void GetTools_lists_operations_with_cyclic_deep_and_json_dom_models()
    {
        var catalog = new OperationCatalogBuilder()
            .Add("cyclic", "Takes a cyclic model", (OperationSchemaGeneratorTests.CyclicA model) => 1)
            .Add("deep", "Takes a deep model", (OperationSchemaGeneratorTests.DeepChain.L0 model) => 1)
            .Add("patch", "Takes a JSON document", (Newtonsoft.Json.Linq.JObject body) => 1)
            .Build();
        var adapter = new McpOperationAdapter(catalog, new OperationInvoker(new SingleServiceProvider(new object())));

        var tools = adapter.GetTools();

        Assert.Equal(["cyclic", "deep", "patch"], tools.Select(tool => tool.Name).Order(StringComparer.Ordinal));
        Assert.Equal(3, adapter.CreateServerTools().Count());
    }

    [Fact]
    public async Task Tool_names_are_qualified_by_category_only_when_an_operation_name_is_ambiguous()
    {
        var catalog = new OperationCatalogBuilder()
            .Add("get", "Gets a country", () => "country", options => options.Category = "api country")
            .Add("get", "Gets an order", () => "order", options => options.Category = "api order")
            .Add("ping", "Pings", () => "pong", options => options.Category = "api")
            .Build();
        var adapter = new McpOperationAdapter(catalog, new OperationInvoker(new SingleServiceProvider(new object())));

        Assert.Equal(["api_country_get", "api_order_get", "ping"], adapter.GetTools().Select(tool => tool.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["api_country_get", "api_order_get", "ping"], adapter.CreateServerTools().Select(tool => tool.ProtocolTool.Name).Order(StringComparer.Ordinal));
        var result = await adapter.InvokeAsync("api_order_get", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("order", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    [Fact]
    public async Task InvokeAsync_resolves_operation_by_alias()
    {
        var adapter = new McpOperationAdapter(
            OperationCatalog.Discover(typeof(GreetingOperations)),
            new OperationInvoker(new SingleServiceProvider(new GreetingOperations())));

        var arguments = new Dictionary<string, JsonElement>
        {
            ["name"] = JsonDocument.Parse("\"Ada\"").RootElement.Clone()
        };

        var result = await adapter.InvokeAsync("hello", arguments, TestContext.Current.CancellationToken);

        Assert.Null(result.IsError);
        Assert.Equal("Hello, Ada!", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    [Fact]
    public async Task InvokeAsync_returns_structured_error_for_unknown_operation()
    {
        var adapter = new McpOperationAdapter(
            OperationCatalog.Discover(typeof(GreetingOperations)),
            new OperationInvoker(new SingleServiceProvider(new GreetingOperations())));

        var result = await adapter.InvokeAsync("missing", cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains("Unknown operation 'missing'", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    [Fact]
    public async Task InvokeAsync_returns_structured_error_when_operation_is_cancelled()
    {
        var adapter = new McpOperationAdapter(
            OperationCatalog.Discover(typeof(GreetingOperations)),
            new OperationInvoker(new SingleServiceProvider(new GreetingOperations())));

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = await adapter.InvokeAsync("slow", cancellationToken: cts.Token);

        Assert.True(result.IsError);
        Assert.Contains("cancel", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InvokeAsync_returns_structured_error_for_missing_required_argument()
    {
        var adapter = new McpOperationAdapter(
            OperationCatalog.Discover(typeof(GreetingOperations)),
            new OperationInvoker(new SingleServiceProvider(new GreetingOperations())));

        var result = await adapter.InvokeAsync("repeat", cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Contains("times", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    [Fact]
    public async Task InvokeAsync_returns_structured_error_when_reflected_operation_throws()
    {
        var adapter = new McpOperationAdapter(
            OperationCatalog.Discover(typeof(GreetingOperations)),
            new OperationInvoker(
                new SingleServiceProvider(new GreetingOperations()),
                policies: [new DangerousOperationConfirmationPolicy((_, _, _) => ValueTask.FromResult(true))]));

        var result = await adapter.InvokeAsync("fail", cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.DoesNotContain("boom", text);
        Assert.Contains("Correlation id:", text);
    }

    [Fact]
    public void GetTools_emits_no_annotations_unless_hints_are_set()
    {
        var adapter = new McpOperationAdapter(
            OperationCatalog.Discover(typeof(GreetingOperations)),
            new OperationInvoker(new SingleServiceProvider(new GreetingOperations())));

        var tools = adapter.GetTools().ToDictionary(tool => tool.Name);

        Assert.Null(tools["greet"].Annotations);
        Assert.Null(tools["fail"].Annotations);
        Assert.True(tools["hinted"].Annotations!.ReadOnlyHint);
        Assert.Null(tools["hinted"].Annotations!.DestructiveHint);
        Assert.Equal("Hinted", tools["hinted"].Annotations!.Title);
    }

    [Fact]
    public async Task AddMcpServerTools_registers_native_tools_for_catalog_projection()
    {
        var catalog = new OperationCatalogBuilder()
            .AddMcpServerTools(
                typeof(NativeMcpTools).Assembly,
                type => type == typeof(NativeMcpTools) ? new NativeMcpTools() : null,
                options =>
                {
                    options.SafetyMapping = McpToolSafetyMapping.DestructiveIsDangerous;
                    options.Include = method => method.DeclaringType == typeof(NativeMcpTools);
                })
            .Build();
        var confirmationPolicies = new IOperationInvocationPolicy[]
        {
            new DangerousOperationConfirmationPolicy((_, _, _) => ValueTask.FromResult(true)),
        };
        var adapter = new McpOperationAdapter(
            catalog,
            new OperationInvoker(new SingleServiceProvider(new NativeMcpTools()), policies: confirmationPolicies));
        var outputDirectory = Path.Combine(Path.GetTempPath(), $"dotnet-agent-surface-{Guid.NewGuid():N}");

        try
        {
            new SkillReferenceGenerator().Generate(catalog, outputDirectory);

            var operation = Assert.Single(catalog.Operations);
            var tool = Assert.Single(adapter.GetTools());
            var commandLine = new OperationCommandLineAdapter(
                catalog,
                new OperationInvoker(new SingleServiceProvider(new NativeMcpTools()), policies: confirmationPolicies));
            var cliResult = await commandLine.ExecuteAsync(["native-greet", "--name", "Ada"], TestContext.Current.CancellationToken);
            var result = await adapter.InvokeAsync("native-greet", ArgumentsFor("Ada"), TestContext.Current.CancellationToken);

            Assert.Equal("native-greet", operation.Name);
            Assert.Equal("Native MCP greeting", operation.Description);
            Assert.True(operation.IsIdempotent);
            Assert.Equal(AgentSafetyLevel.Dangerous, operation.SafetyLevel);
            Assert.Equal("native-greet", tool.Name);
            Assert.Equal(0, cliResult.ExitCode);
            Assert.Equal("Hello, Ada!", cliResult.Output);
            Assert.Contains("`native-greet`", File.ReadAllText(Path.Combine(outputDirectory, "SKILL.md")));
            Assert.Equal("Hello, Ada!", Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        }
        finally
        {
            if (Directory.Exists(outputDirectory))
            {
                Directory.Delete(outputDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public void CreateOptions_surfaces_server_instructions_when_supplied()
    {
        var adapter = new McpOperationAdapter(
            OperationCatalog.Discover(typeof(GreetingOperations)),
            new OperationInvoker(new SingleServiceProvider(new GreetingOperations())));
        var server = new McpOperationServer(adapter, serverInstructions: "Prefer 'greet' over ad hoc text replies.");

        var options = server.CreateOptions();

        Assert.Equal("Prefer 'greet' over ad hoc text replies.", options.ServerInstructions);
    }

    [Fact]
    public void CreateOptions_leaves_server_instructions_null_by_default()
    {
        var adapter = new McpOperationAdapter(
            OperationCatalog.Discover(typeof(GreetingOperations)),
            new OperationInvoker(new SingleServiceProvider(new GreetingOperations())));
        var server = new McpOperationServer(adapter);

        var options = server.CreateOptions();

        Assert.Null(options.ServerInstructions);
    }

    private static Dictionary<string, JsonElement> ArgumentsFor(string name) => new()
    {
        ["name"] = JsonDocument.Parse(JsonSerializer.Serialize(name)).RootElement.Clone()
    };

    [McpServerToolType]
    private sealed class NativeMcpTools
    {
        [McpServerTool(Name = "native-greet", Title = "Native MCP greeting", Destructive = true, Idempotent = true)]
        [Description("Native MCP greeting")]
        public string Greet(string name) => $"Hello, {name}!";
    }

    private sealed class GreetingOperations
    {
        [AgentOperation("greet", "Greets a person", Aliases = ["hello"])]
        public string Greet(string name) => $"Hello, {name}!";

        [AgentOperation("fail", "Always fails", SafetyLevel = AgentSafetyLevel.Dangerous)]
        public void Fail() => throw new InvalidOperationException("boom");

        [AgentOperation("hinted", "Has hints", ReadOnly = true, Title = "Hinted")]
        public string Hinted() => "x";

        [AgentOperation("slow", "Checks cancellation")]
        public void Slow(CancellationToken cancellationToken) => cancellationToken.ThrowIfCancellationRequested();

        [AgentOperation("repeat", "Repeats a greeting")]
        public string Repeat(int times) => string.Concat(Enumerable.Repeat("Hi! ", times));
    }

    private sealed class SingleServiceProvider(object service) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType.IsInstanceOfType(service) ? service : null;
    }
}
