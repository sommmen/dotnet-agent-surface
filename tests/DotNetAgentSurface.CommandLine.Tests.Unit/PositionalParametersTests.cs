using DotNetAgentSurface.Core;

namespace DotNetAgentSurface.CommandLine.Tests.Unit;

public sealed class PositionalParametersTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"agent-surface-positional-{Guid.NewGuid():N}");

    public PositionalParametersTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public async Task Positional_token_fills_the_parameter_like_the_flag()
    {
        var positional = await Execute("get", "order/1");
        var flag = await Execute("get", "--path", "order/1");

        Assert.Equal(0, positional.ExitCode);
        Assert.Equal(flag.Output, positional.Output);
        Assert.Equal("order/1|", positional.Output);
    }

    [Fact]
    public async Task Positional_tokens_mix_with_flags_in_any_order()
    {
        var after = await Execute("get", "order/1", "--query", "a=b", "--query", "c=d");
        var before = await Execute("get", "--query", "a=b", "order/1");

        Assert.Equal("order/1|a=b,c=d", after.Output);
        Assert.Equal("order/1|a=b", before.Output);
    }

    [Fact]
    public async Task Optional_second_positional_may_be_omitted()
    {
        var one = await Execute("route", "order/1");
        var two = await Execute("route", "order/1", "post");

        Assert.Equal("order/1|", one.Output);
        Assert.Equal("order/1|post", two.Output);
    }

    [Fact]
    public async Task Last_collection_positional_receives_the_remaining_tokens()
    {
        var result = await Execute("join", "a", "b", "c");

        Assert.Equal("a,b,c", result.Output);
    }

    [Fact]
    public async Task Too_many_positionals_is_a_usage_error_listing_the_usage()
    {
        var result = await Execute("get", "order/1", "extra");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Unexpected positional argument 'extra'", result.Error);
        Assert.Contains("Usage: get <path> [--query <string[]>]", result.Error);
    }

    [Theory]
    [InlineData("--path", "x", "y")]
    [InlineData("y", "--path", "x")]
    public async Task Positional_and_flag_for_the_same_parameter_is_a_usage_error(params string[] arguments)
    {
        var result = await Execute(["get", .. arguments]);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("specified more than once", result.Error);
        Assert.Contains("path", result.Error);
    }

    [Fact]
    public async Task Double_dash_ends_flag_parsing()
    {
        var result = await Execute("get", "--", "-weird");
        var flagLike = await Execute("get", "--", "--query");
        var help = await Execute("get", "--", "--help");

        Assert.Equal("-weird|", result.Output);
        Assert.Equal("--query|", flagLike.Output);
        Assert.Equal("--help|", help.Output);
    }

    [Fact]
    public async Task Single_dash_stays_the_standard_input_value()
    {
        var options = new OperationCommandLineOptions { Input = new StringReader("from stdin") };

        var result = await Execute(options, "get", "-");

        Assert.Equal("from stdin|", result.Output);
    }

    [Fact]
    public async Task At_file_works_positionally()
    {
        var file = Path.Combine(_directory, "path.txt");
        await File.WriteAllTextAsync(file, "from-file", TestContext.Current.CancellationToken);

        var result = await Execute("get", "@" + file);

        Assert.Equal("from-file|", result.Output);
    }

    [Fact]
    public async Task Operations_without_positional_parameters_still_reject_stray_arguments()
    {
        var result = await Execute("plain", "stray");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Unexpected positional argument", result.Error);
    }

    [Fact]
    public async Task Missing_required_positional_is_reported_as_a_missing_input()
    {
        var result = await Execute("get");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("--path", result.Error);
    }

    [Fact]
    public async Task Help_shows_positionals_first_in_the_usage_line_and_marks_the_flag()
    {
        var get = await Execute("get", "--help");
        var route = await Execute("route", "--help");

        Assert.Contains("Usage: get <path> [--query <string[]>]", get.Output);
        Assert.Contains("--path <string> (required, positional 1)", get.Output);
        Assert.Contains("Usage: route <path> [<method>]", route.Output);
        Assert.Contains("(optional, positional 2)", route.Output);
    }

    private Task<CommandLineExecutionResult> Execute(params string[] arguments) => Execute(null, arguments);

    private async Task<CommandLineExecutionResult> Execute(OperationCommandLineOptions? options, params string[] arguments)
    {
        var catalog = new OperationCatalogBuilder()
            .Add("get", "Gets a path", Get, registration => registration.PositionalParameters.Add("path"))
            .Add("route", "Describes a route", Route, registration => registration.PositionalParameters.AddRange(["path", "method"]))
            .Add("join", "Joins", Join, registration => registration.PositionalParameters.Add("items"))
            .Add("plain", "No positionals", () => "plain")
            .Build();
        var adapter = new OperationCommandLineAdapter(
            catalog,
            new OperationInvoker(new SingleServiceProvider(new object())),
            new ToonAgentOutputRenderer(),
            options: options);
        return await adapter.ExecuteAsync(arguments, TestContext.Current.CancellationToken);
    }

    private static string Get(string path, string[]? query = null) => $"{path}|{string.Join(",", query ?? [])}";

    private static string Route(string path, string? method = null) => $"{path}|{method}";

    private static string Join(string[] items) => string.Join(",", items);

    private sealed class SingleServiceProvider(object service) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType.IsInstanceOfType(service) ? service : null;
    }
}

