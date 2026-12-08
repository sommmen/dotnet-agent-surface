using DotNetAgentSurface.CommandLine;
using Newtonsoft.Json.Linq;

namespace DotNetAgentSurface.Core.Tests.Unit;

public sealed class OperationCommandLineAdapterTests
{
    [Fact]
    public async Task ExecuteAsync_renders_help_and_invokes_shared_pipeline()
    {
        var adapter = CreateAdapter();

        var help = await adapter.ExecuteAsync([], TestContext.Current.CancellationToken);
        var invocation = await adapter.ExecuteAsync(["echo", "--value", "hello"], TestContext.Current.CancellationToken);

        Assert.Equal(0, help.ExitCode);
        Assert.Contains("echo", help.Output);
        Assert.Equal(0, invocation.ExitCode);
        Assert.Equal("hello", invocation.Output);
    }

    [Fact]
    public async Task ExecuteAsync_returns_usage_error_for_malformed_input()
    {
        var result = await CreateAdapter().ExecuteAsync(["echo", "--value"], TestContext.Current.CancellationToken);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("The --value flag requires a value", result.Error);
    }

    [Fact]
    public async Task ExecuteAsync_rejects_unknown_operation_flag_with_valid_flags()
    {
        var result = await CreateAdapter().ExecuteAsync(["echo", "--unknown", "value"], TestContext.Current.CancellationToken);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Unknown flag '--unknown'", result.Error);
        Assert.Contains("--value", result.Error);
        Assert.Contains("--output", result.Error);
    }

    [Fact]
    public async Task ExecuteAsync_operation_help_lists_global_flags_without_invoking()
    {
        var result = await CreateAdapter().ExecuteAsync(["echo", "--help"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("--value", result.Output);
        Assert.Contains("--output <toon|json> (alias: --format)", result.Output);
        Assert.Contains("--help, -h", result.Output);
    }

    [Fact]
    public async Task ExecuteAsync_operation_help_renders_parameter_descriptions()
    {
        var source = new StubDocumentationSource(new OperationDocumentation(
            null,
            null,
            new Dictionary<string, string> { ["value"] = "The value to echo back." },
            null));
        var catalog = OperationCatalog.Discover(source, typeof(CliOperations));
        var adapter = new OperationCommandLineAdapter(catalog, new OperationInvoker(new SingleServiceProvider(new CliOperations())));

        var result = await adapter.ExecuteAsync(["echo", "--help"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("--value <string> (required) - The value to echo back.", result.Output);
    }

    [Fact]
    public async Task ExecuteAsync_resolves_operation_by_alias()
    {
        var invocation = await CreateAdapter().ExecuteAsync(["say", "--value", "hello"], TestContext.Current.CancellationToken);

        Assert.Equal(0, invocation.ExitCode);
        Assert.Equal("hello", invocation.Output);
    }

    [Fact]
    public async Task ExecuteAsync_returns_cancellation_exit_code()
    {
        var result = await CreateAdapter().ExecuteAsync(["cancel"], TestContext.Current.CancellationToken);

        Assert.Equal(130, result.ExitCode);
        Assert.Contains("cancelled", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.True(string.IsNullOrEmpty(result.Output));
    }

    [Fact]
    public async Task ExecuteAsync_returns_successful_acknowledgement_for_explicit_idempotent_no_op()
    {
        var result = await CreateAdapter().ExecuteAsync(["ensure-state"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("State already applied.", result.Output);
        Assert.True(string.IsNullOrEmpty(result.Error));
    }

    [Fact]
    public async Task ExecuteAsync_routes_nested_category_operations()
    {
        var adapter = CreateCategoryAdapter();

        var invocation = await adapter.ExecuteAsync(["projects", "archived", "list", "--value", "hello"], TestContext.Current.CancellationToken);

        Assert.Equal(0, invocation.ExitCode);
        Assert.Equal("hello", invocation.Output);
    }

    [Fact]
    public async Task ExecuteAsync_still_routes_root_operations_when_categories_exist()
    {
        var adapter = CreateCategoryAdapter();

        var invocation = await adapter.ExecuteAsync(["ping", "--value", "hello"], TestContext.Current.CancellationToken);

        Assert.Equal(0, invocation.ExitCode);
        Assert.Equal("hello", invocation.Output);
    }

    [Fact]
    public async Task ExecuteAsync_returns_category_scoped_help_for_partial_category_path()
    {
        var adapter = CreateCategoryAdapter();

        var invocation = await adapter.ExecuteAsync(["customers"], TestContext.Current.CancellationToken);

        Assert.Equal(0, invocation.ExitCode);
        Assert.Contains("find-customer", invocation.Output);
        Assert.DoesNotContain("Unknown operation", invocation.Output);
    }

    [Fact]
    public async Task ExecuteAsync_returns_category_scoped_help_for_nested_category_via_help_flag()
    {
        var adapter = CreateCategoryAdapter();

        var invocation = await adapter.ExecuteAsync(["projects", "--help"], TestContext.Current.CancellationToken);

        Assert.Equal(0, invocation.ExitCode);
        Assert.Contains("archived", invocation.Output);
    }

    [Fact]
    public async Task ExecuteAsync_fails_clearly_for_unknown_category()
    {
        var adapter = CreateCategoryAdapter();

        var invocation = await adapter.ExecuteAsync(["bogus-category", "leaf"], TestContext.Current.CancellationToken);

        Assert.Equal(2, invocation.ExitCode);
        Assert.Contains("Unknown operation 'bogus-category'", invocation.Error);
    }

    [Fact]
    public async Task ExecuteAsync_fails_clearly_for_unknown_operation_within_known_category()
    {
        var adapter = CreateCategoryAdapter();

        var invocation = await adapter.ExecuteAsync(["customers", "bogus-op"], TestContext.Current.CancellationToken);

        Assert.Equal(2, invocation.ExitCode);
        Assert.Contains("Unknown operation 'bogus-op'", invocation.Error);
    }

    [Fact]
    public async Task ExecuteAsync_routes_same_leaf_name_operations_in_different_categories()
    {
        var adapter = CreateCategoryAdapter();

        var customersList = await adapter.ExecuteAsync(["customers", "list-items", "--value", "customers-list"], TestContext.Current.CancellationToken);
        var projectsList = await adapter.ExecuteAsync(["projects", "list-items", "--value", "projects-list"], TestContext.Current.CancellationToken);

        Assert.Equal(0, customersList.ExitCode);
        Assert.Equal("customers-list", customersList.Output);
        Assert.Equal(0, projectsList.ExitCode);
        Assert.Equal("projects-list", projectsList.Output);
    }

    [Fact]
    public async Task ExecuteAsync_root_help_lists_categories_and_root_operations()
    {
        var adapter = CreateCategoryAdapter();

        var help = await adapter.ExecuteAsync([], TestContext.Current.CancellationToken);

        Assert.Equal(0, help.ExitCode);
        Assert.Contains("ping", help.Output);
        Assert.Contains("customers", help.Output);
        Assert.Contains("projects", help.Output);
        Assert.Contains("<category> [<sub-category> ...] --help", help.Output);
    }

    [Fact]
    public async Task ExecuteAsync_operation_help_renders_a_json_dom_parameter_as_json()
    {
        var catalog = OperationCatalog.Discover(typeof(JsonDomOperations));
        var adapter = new OperationCommandLineAdapter(catalog, new OperationInvoker(new SingleServiceProvider(new JsonDomOperations())));

        var help = await adapter.ExecuteAsync(["patch", "--help"], TestContext.Current.CancellationToken);

        Assert.Equal(0, help.ExitCode);
        Assert.Contains("--body <json>", help.Output);
    }

    private static OperationCommandLineAdapter CreateAdapter()
    {
        var catalog = OperationCatalog.Discover(typeof(CliOperations));
        return new OperationCommandLineAdapter(catalog, new OperationInvoker(new SingleServiceProvider(new CliOperations())));
    }

    private static OperationCommandLineAdapter CreateCategoryAdapter()
    {
        var catalog = OperationCatalog.Discover(typeof(CategoryOperations));
        return new OperationCommandLineAdapter(catalog, new OperationInvoker(new SingleServiceProvider(new CategoryOperations())));
    }

    private sealed class CliOperations
    {
        [AgentOperation("echo", "Returns the supplied value", Aliases = ["say"])]
        public string Echo(string value) => value;

        [AgentOperation("ensure-state", "Ensures state", IsIdempotent = true)]
        public OperationNoOp EnsureState() => OperationNoOp.AlreadyApplied("State already applied.");

        [AgentOperation("cancel", "Cancels execution")]
        public string Cancel() => throw new OperationCanceledException();
    }

    private sealed class JsonDomOperations
    {
        [AgentOperation("patch", "Patches with a JSON document")]
        public string Patch(JObject body) => body.ToString();
    }

    private sealed class CategoryOperations
    {
        [AgentOperation("ping", "Root-level ping")]
        public string Ping(string value) => value;

        [AgentOperation("find-customer", "Finds a customer", Category = "customers")]
        public string FindCustomer(string value) => value;

        [AgentOperation("list-items", "Lists customer items", Category = "customers")]
        public string ListCustomerItems(string value) => value;

        [AgentOperation("list-items", "Lists project items", Category = "projects")]
        public string ListProjectItems(string value) => value;

        [AgentOperation("list", "Lists archived projects", Category = "projects archived")]
        public string ListArchivedProjects(string value) => value;
    }

    private sealed class SingleServiceProvider(object service) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType.IsInstanceOfType(service) ? service : null;
    }

    private sealed class StubDocumentationSource(OperationDocumentation documentation) : IOperationDocumentationSource
    {
        public OperationDocumentation? GetDocumentation(System.Reflection.MethodInfo method) => documentation;
    }
}
