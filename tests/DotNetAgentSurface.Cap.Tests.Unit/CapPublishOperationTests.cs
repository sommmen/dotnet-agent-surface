using System.Text.Json;
using DotNetAgentSurface.Core;
using DotNetCore.CAP;
using DotNetCore.CAP.Messages;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DotNetAgentSurface.Cap.Tests.Unit;

public sealed class CapPublishOperationTests
{
    private static readonly OperationInvocationContext CliContext = new() { Surface = AgentSurface.Cli };

    [Fact]
    public void AddCapPublishOperation_registers_a_confirm_operation_with_the_expected_schema()
    {
        var catalog = new OperationCatalogBuilder().AddCapPublishOperation(new RecordingPublisher()).Build();

        var operation = CapTestHost.Operation(catalog, "publish-cap-message");
        Assert.Equal(AgentSafetyLevel.Confirm, operation.SafetyLevel);
        Assert.Equal("CAP", operation.Category);
        var properties = CapTestHost.InputSchema(operation);
        var names = properties.EnumerateObject().Select(property => property.Name).Order().ToArray();
        Assert.Equal(["callbackName", "delaySeconds", "headers", "name", "payload"], names);
    }

    [Fact]
    public async Task Publish_calls_the_publisher_with_payload_a_fresh_header_dictionary_and_callback()
    {
        var publisher = new RecordingPublisher();
        var catalog = new OperationCatalogBuilder().AddCapPublishOperation(publisher).Build();
        using var provider = new ServiceCollection().BuildServiceProvider();

        var result = await CapTestHost.RunAsync(provider, catalog, "publish-cap-message", new
        {
            name = "orders.created",
            payload = new { orderId = 42 },
            headers = new Dictionary<string, string> { ["x-tenant"] = "a" },
            callbackName = "orders.reply",
        });

        Assert.True(result.Succeeded, result.Error);
        var published = Assert.Single(publisher.Published);
        Assert.Equal("orders.created", published.Name);
        Assert.Equal(42, ((JsonElement)published.Value!).GetProperty("orderId").GetInt32());
        Assert.Equal("a", published.Headers["x-tenant"]);
        Assert.Equal("orders.reply", published.Headers[Headers.CallbackName]);
        Assert.Null(published.Delay);
        var acknowledgement = Assert.IsType<CapPublishResult>(result.Value);
        Assert.Equal("orders.created", acknowledgement.Name);
        Assert.Equal(published.Headers[Headers.MessageId], acknowledgement.MessageId);
        Assert.Null(acknowledgement.DelayedUntil);
    }

    [Fact]
    public async Task Publish_with_a_delay_uses_PublishDelayAsync()
    {
        var publisher = new RecordingPublisher();
        var catalog = new OperationCatalogBuilder().AddCapPublishOperation(publisher).Build();
        using var provider = new ServiceCollection().BuildServiceProvider();

        var result = await CapTestHost.RunAsync(provider, catalog, "publish-cap-message", new { name = "orders.created", payload = new { orderId = 1 }, delaySeconds = 90 });

        Assert.True(result.Succeeded, result.Error);
        var published = Assert.Single(publisher.Published);
        Assert.Equal(TimeSpan.FromSeconds(90), published.Delay);
        Assert.NotNull(Assert.IsType<CapPublishResult>(result.Value).DelayedUntil);
    }

    [Fact]
    public async Task Publish_without_a_payload_publishes_a_null_body()
    {
        var publisher = new RecordingPublisher();
        var catalog = new OperationCatalogBuilder().AddCapPublishOperation(publisher).Build();
        using var provider = new ServiceCollection().BuildServiceProvider();

        var result = await CapTestHost.RunAsync(provider, catalog, "publish-cap-message", new { name = "ping" });

        Assert.True(result.Succeeded, result.Error);
        Assert.Null(Assert.Single(publisher.Published).Value);
    }

    [Fact]
    public async Task Publish_without_confirmation_is_rejected_and_nothing_is_published()
    {
        var publisher = new RecordingPublisher();
        var catalog = new OperationCatalogBuilder().AddCapPublishOperation(publisher).Build();
        using var provider = new ServiceCollection().BuildServiceProvider();

        var result = await CapTestHost.RunAsync(provider, catalog, "publish-cap-message", new { name = "orders.created" }, confirmed: false);

        Assert.False(result.Succeeded);
        Assert.True(result.IsConfirmationRequired);
        Assert.Empty(publisher.Published);
    }

    [Fact]
    public async Task Publish_resolves_the_publisher_from_the_invocation_services_when_none_is_given()
    {
        var publisher = new RecordingPublisher();
        var catalog = new OperationCatalogBuilder().AddCapPublishOperation().Build();
        using var provider = new ServiceCollection().AddSingleton<ICapPublisher>(publisher).BuildServiceProvider();

        var result = await CapTestHost.RunAsync(provider, catalog, "publish-cap-message", new { name = "orders.created", payload = new { orderId = 3 } });

        Assert.True(result.Succeeded, result.Error);
        Assert.Single(publisher.Published);
    }

    [Fact]
    public async Task Publish_when_CAP_is_not_registered_fails_with_a_clear_message()
    {
        var catalog = new OperationCatalogBuilder().AddCapPublishOperation().Build();
        using var provider = new ServiceCollection().BuildServiceProvider();

        var result = await CapTestHost.CreateInvoker(provider).InvokeAsync(
            CapTestHost.Operation(catalog, "publish-cap-message"),
            CapTestHost.Inputs(new { name = "orders.created" }),
            TestContext.Current.CancellationToken,
            OperationConfirmation.Confirmed,
            CliContext);

        Assert.False(result.Succeeded);
        Assert.Contains("AddCap", result.Error);
    }

    [Fact]
    public async Task AllowedTopics_rejects_an_unlisted_topic_before_publishing()
    {
        var publisher = new RecordingPublisher();
        var catalog = new OperationCatalogBuilder()
            .AddCapPublishOperation(publisher, options => options.AllowedTopics = topic => topic.StartsWith("orders.", StringComparison.Ordinal))
            .Build();
        using var provider = new ServiceCollection().BuildServiceProvider();

        var rejected = await CapTestHost.RunAsync(provider, catalog, "publish-cap-message", new { name = "billing.paid" });
        var allowed = await CapTestHost.RunAsync(provider, catalog, "publish-cap-message", new { name = "orders.created" });

        Assert.False(rejected.Succeeded);
        Assert.Contains("billing.paid", rejected.Error);
        Assert.True(allowed.Succeeded, allowed.Error);
        Assert.Equal("orders.created", Assert.Single(publisher.Published).Name);
    }

    [Fact]
    public void Options_rename_recategorise_and_raise_the_safety_level()
    {
        var catalog = new OperationCatalogBuilder()
            .AddCapPublishOperation(new RecordingPublisher(), options =>
            {
                options.OperationName = "emit";
                options.Category = "Events";
                options.SafetyLevel = AgentSafetyLevel.Dangerous;
            })
            .Build();

        var operation = CapTestHost.Operation(catalog, "emit");
        Assert.Equal("Events", operation.Category);
        Assert.Equal(AgentSafetyLevel.Dangerous, operation.SafetyLevel);
    }

    [Fact]
    public async Task Publish_through_the_in_memory_transport_delivers_to_the_subscriber()
    {
        using var provider = CapTestHost.BuildProvider();
        var bootstrapper = provider.GetRequiredService<IBootstrapper>();
        await bootstrapper.BootstrapAsync(TestContext.Current.CancellationToken);
        var catalog = new OperationCatalogBuilder().AddCapPublishOperation().Build();
        var sink = provider.GetRequiredService<RecordingSink>();

        try
        {
            var result = await CapTestHost.RunAsync(provider, catalog, "publish-cap-message", new
            {
                name = "orders.created",
                payload = new { orderId = 42, customer = "contoso" },
            });

            Assert.True(result.Succeeded, result.Error);
            var received = await WaitForAsync(sink, TimeSpan.FromSeconds(15));
            Assert.Equal(42, received.OrderId);
            Assert.Equal("contoso", received.Customer);
        }
        finally
        {
            foreach (var hosted in provider.GetServices<IHostedService>())
            {
                await hosted.StopAsync(CancellationToken.None);
            }
        }
    }

    private static async Task<Received> WaitForAsync(RecordingSink sink, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (sink.Received.TryPeek(out var received))
            {
                return received;
            }

            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        throw new TimeoutException("The subscriber did not receive the published message.");
    }
}

internal sealed record PublishedMessage(string Name, object? Value, IDictionary<string, string?> Headers, TimeSpan? Delay);

internal sealed class RecordingPublisher : ICapPublisher
{
    public List<PublishedMessage> Published { get; } = [];

    public IServiceProvider ServiceProvider => throw new NotSupportedException();

    public ICapTransaction? Transaction { get; set; }

    public Task PublishAsync<T>(string name, T? contentObj, string? callbackName = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The operation must publish through the headers overload.");

    public Task PublishAsync<T>(string name, T? contentObj, IDictionary<string, string?> headers, CancellationToken cancellationToken = default)
    {
        headers[Headers.MessageId] = Guid.NewGuid().ToString("N");
        Published.Add(new PublishedMessage(name, contentObj, headers, null));
        return Task.CompletedTask;
    }

    public Task PublishDelayAsync<T>(TimeSpan delayTime, string name, T? contentObj, IDictionary<string, string?> headers, CancellationToken cancellationToken = default)
    {
        headers[Headers.MessageId] = Guid.NewGuid().ToString("N");
        Published.Add(new PublishedMessage(name, contentObj, headers, delayTime));
        return Task.CompletedTask;
    }

    public Task PublishDelayAsync<T>(TimeSpan delayTime, string name, T? contentObj, string? callbackName = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public void Publish<T>(string name, T? contentObj, string? callbackName = null) => throw new NotSupportedException();

    public void Publish<T>(string name, T? contentObj, IDictionary<string, string?> headers) => throw new NotSupportedException();

    public void PublishDelay<T>(TimeSpan delayTime, string name, T? contentObj, IDictionary<string, string?> headers) => throw new NotSupportedException();

    public void PublishDelay<T>(TimeSpan delayTime, string name, T? contentObj, string? callbackName = null) => throw new NotSupportedException();
}
