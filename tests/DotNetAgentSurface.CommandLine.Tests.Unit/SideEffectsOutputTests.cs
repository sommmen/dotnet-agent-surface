using System.Text.Json;
using System.Text.Json.Nodes;
using DotNetAgentSurface.Core;

namespace DotNetAgentSurface.CommandLine.Tests.Unit;

public sealed class SideEffectsOutputTests
{
    [Fact]
    public async Task Object_result_gets_side_effects_as_root_properties_after_fields_projection()
    {
        var result = await CreateAdapter(new JsonAgentOutputRenderer()).ExecuteAsync(["person", "--fields", "name"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        var output = JsonNode.Parse(result.Output)!.AsObject();
        Assert.Equal("ann", output["name"]!.GetValue<string>());
        Assert.Null(output["age"]);
        Assert.Equal("m-1", output["events"]!["Published"]![0]!["MessageId"]!.GetValue<string>());
    }

    [Fact]
    public async Task Scalar_result_is_wrapped_with_the_side_effects()
    {
        var result = await CreateAdapter(new JsonAgentOutputRenderer()).ExecuteAsync(["number"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        var output = JsonNode.Parse(result.Output)!.AsObject();
        Assert.Equal(42, output["result"]!.GetValue<int>());
        Assert.NotNull(output["events"]);
    }

    [Fact]
    public async Task List_result_keeps_its_count_and_items_next_to_the_side_effects()
    {
        var result = await CreateAdapter(new JsonAgentOutputRenderer()).ExecuteAsync(["list"], TestContext.Current.CancellationToken);

        var output = JsonNode.Parse(result.Output)!.AsObject();
        Assert.Equal(2, output["count"]!.GetValue<int>());
        Assert.NotNull(output["events"]);
    }

    [Fact]
    public async Task Text_result_is_followed_by_the_rendered_side_effects_after_a_blank_line()
    {
        var result = await CreateAdapter(new ToonAgentOutputRenderer()).ExecuteAsync(["text"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.StartsWith("hello\n\nevents", result.Output);
        Assert.Contains("m-1", result.Output);
    }

    [Fact]
    public async Task Failure_keeps_the_error_on_stderr_and_writes_the_side_effects_to_stdout()
    {
        var result = await CreateAdapter(new JsonAgentOutputRenderer()).ExecuteAsync(["fail"], TestContext.Current.CancellationToken);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("broken", result.Error);
        Assert.DoesNotContain("m-1", result.Error);
        Assert.Equal("m-1", JsonNode.Parse(result.Output)!["events"]!["Published"]![0]!["MessageId"]!.GetValue<string>());
    }

    [Fact]
    public async Task Legacy_raw_json_mode_ignores_side_effects()
    {
        var result = await CreateAdapter(null).ExecuteAsync(["person"], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(JsonSerializer.Serialize(new { name = "ann", age = 30 }), result.Output);
    }

    private static OperationCommandLineAdapter CreateAdapter(IAgentOutputRenderer? renderer)
    {
        var catalog = OperationCatalog.Discover(typeof(SideEffectOperations));
        var options = new OperationInvokerOptions();
        options.Filters.Add(new EventsFilter());
        var invoker = new OperationInvoker(new SingleServiceProvider(new SideEffectOperations()), options: options);
        return new OperationCommandLineAdapter(catalog, invoker, renderer);
    }

    // ReSharper disable NotAccessedPositionalProperty.Local - read through JSON serialization
    private sealed record FakeEvent(string MessageId, string Topic);

    private sealed record FakeEvents(IReadOnlyList<FakeEvent> Published);
    // ReSharper restore NotAccessedPositionalProperty.Local

    private sealed class EventsFilter : OperationInvocationFilter
    {
        public override ValueTask<OperationInvocationResult> OnInvokedAsync(OperationInvocationFilterContext context, OperationInvocationResult result) =>
            new(result with
            {
                SideEffects = new Dictionary<string, object?> { ["events"] = new FakeEvents([new FakeEvent("m-1", "dev.orders.created")]) },
            });
    }

    // ReSharper disable UnusedMember.Local - invoked by name through OperationCatalog reflection
    private sealed class SideEffectOperations
    {
        [AgentOperation("person", "Returns an object")]
        public object Person() => new { name = "ann", age = 30 };

        [AgentOperation("number", "Returns a scalar")]
        public int Number() => 42;

        [AgentOperation("list", "Returns a list")]
        public object[] List() => [new { id = 1 }, new { id = 2 }];

        [AgentOperation("text", "Returns text")]
        public string Text() => "hello";

        [AgentOperation("fail", "Fails")]
        public string Fail() => throw new OperationException("broken");
    }
    // ReSharper restore UnusedMember.Local

    private sealed class SingleServiceProvider(object service) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType.IsInstanceOfType(service) ? service : null;
    }
}
