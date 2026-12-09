using System.Text.Json;

namespace DotNetAgentSurface.Core.Tests.Unit;

public sealed class OperationInvokerTests
{
    [Fact]
    public async Task InvokeAsync_binds_values_defaults_and_service_target()
    {
        var operation = OperationCatalog.Discover(typeof(MathOperations)).Operations.Single();
        var invoker = new OperationInvoker(new SingleServiceProvider(new MathOperations()));
        var inputs = new Dictionary<string, JsonElement> { ["left"] = JsonDocument.Parse("3").RootElement.Clone() };

        var result = await invoker.InvokeAsync(operation, inputs, TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded);
        Assert.Equal(5, result.Value);
    }

    [Fact]
    public async Task InvokeAsync_returns_stable_failure_for_missing_required_input()
    {
        var operation = OperationCatalog.Discover(typeof(MathOperations)).Operations.Single();
        var invoker = new OperationInvoker(new SingleServiceProvider(new MathOperations()));

        var result = await invoker.InvokeAsync(operation, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Contains("Required input 'left'", result.Error);
    }

    [Fact]
    public async Task SideEffects_are_empty_by_default_and_a_filter_can_attach_them_to_success_and_failure()
    {
        var operation = OperationCatalog.Discover(typeof(MathOperations)).Operations.Single();
        var plain = new OperationInvoker(new SingleServiceProvider(new MathOperations()));
        var options = new OperationInvokerOptions();
        options.Filters.Add(new SideEffectFilter());
        var filtered = new OperationInvoker(new SingleServiceProvider(new MathOperations()), options: options);
        var inputs = new Dictionary<string, JsonElement> { ["left"] = JsonDocument.Parse("3").RootElement.Clone() };

        var untouched = await plain.InvokeAsync(operation, inputs, TestContext.Current.CancellationToken);
        var succeeded = await filtered.InvokeAsync(operation, inputs, TestContext.Current.CancellationToken);
        var failed = await filtered.InvokeAsync(operation, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(untouched.SideEffects);
        Assert.Equal("sent", succeeded.SideEffects["events"]);
        Assert.False(failed.Succeeded);
        Assert.Equal("sent", failed.SideEffects["events"]);
    }

    [Fact]
    public async Task InvokeAsync_awaits_task_result()
    {
        var operation = OperationCatalog.Discover(typeof(AsyncOperations)).Operations.Single();
        var invoker = new OperationInvoker(new SingleServiceProvider(new AsyncOperations()));
        var inputs = new Dictionary<string, JsonElement> { ["value"] = JsonDocument.Parse("\"hello\"").RootElement.Clone() };

        var result = await invoker.InvokeAsync(operation, inputs, TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded);
        Assert.Equal("HELLO", result.Value);
    }

    [Fact]
    public async Task InvokeAsync_marks_usage_exceptions_and_keeps_the_message_verbatim()
    {
        var invoker = new OperationInvoker(new SingleServiceProvider(new UsageOperations()));
        var catalog = OperationCatalog.Discover(typeof(UsageOperations));

        var sync = await invoker.InvokeAsync(catalog.Operations.Single(operation => operation.Name == "usage"), cancellationToken: TestContext.Current.CancellationToken);
        var async = await invoker.InvokeAsync(catalog.Operations.Single(operation => operation.Name == "usage-async"), cancellationToken: TestContext.Current.CancellationToken);
        var plain = await invoker.InvokeAsync(catalog.Operations.Single(operation => operation.Name == "plain"), cancellationToken: TestContext.Current.CancellationToken);

        foreach (var result in new[] { sync, async })
        {
            Assert.False(result.Succeeded);
            Assert.True(result.IsUsageError);
            Assert.True(result.ErrorIsVerbatim);
            Assert.Equal("No route matches GET /orders/1.\nDid you mean: GET Order/{id}", result.Error);
        }

        Assert.False(plain.IsUsageError);
        Assert.True(plain.ErrorIsVerbatim);
    }

    private sealed class UsageOperations
    {
        [AgentOperation("usage", "Throws a usage error")]
        public string Usage() => throw new OperationUsageException("No route matches GET /orders/1.\nDid you mean: GET Order/{id}");

        [AgentOperation("usage-async", "Throws a usage error asynchronously")]
        public async Task<string> UsageAsync()
        {
            await Task.Yield();
            throw new OperationUsageException("No route matches GET /orders/1.\nDid you mean: GET Order/{id}");
        }

        [AgentOperation("plain", "Throws an operation error")]
        public string Plain() => throw new OperationException("plain failure");
    }
    private sealed class MathOperations
    {
        [AgentOperation("add", "Adds two numbers")]
        public int Add(int left, int right = 2) => left + right;
    }

    private sealed class AsyncOperations
    {
        [AgentOperation("upper", "Uppercases a value")]
        public async ValueTask<string> Upper(string value)
        {
            await Task.Yield();
            return value.ToUpperInvariant();
        }
    }

    private sealed class SideEffectFilter : OperationInvocationFilter
    {
        public override ValueTask<OperationInvocationResult> OnInvokedAsync(OperationInvocationFilterContext context, OperationInvocationResult result) =>
            new(result with { SideEffects = new Dictionary<string, object?> { ["events"] = "sent" } });
    }

    private sealed class SingleServiceProvider(object service) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType.IsInstanceOfType(service) ? service : null;
    }
}
