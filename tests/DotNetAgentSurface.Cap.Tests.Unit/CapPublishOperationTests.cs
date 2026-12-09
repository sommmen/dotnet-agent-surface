using System.Text.Json;
using DotNetAgentSurface.CommandLine;
using DotNetAgentSurface.Core;
using DotNetCore.CAP;
using DotNetCore.CAP.Messages;
using DotNetCore.CAP.Monitoring;
using DotNetCore.CAP.Persistence;
using DotNetCore.CAP.Transport;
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

    private static bool IsAllowedTopic(string topic) => topic.StartsWith("orders.", StringComparison.Ordinal);

    private static OperationCatalog RuntimeCatalog(TimeSpan? sendTimeout = null) =>
        new OperationCatalogBuilder()
            .AddCapPublishOperation(o =>
            {
                o.OperationName = "publish";
                o.Category = "cap";
                o.AllowedTopics = IsAllowedTopic;
                o.SendTimeout = sendTimeout ?? TimeSpan.FromSeconds(10);
            })
            .Build();

    private static async Task<IReadOnlyList<MessageDto>> StoredMessagesAsync(IServiceProvider provider, string topic, string? status = null)
    {
        var page = await provider.GetRequiredService<IDataStorage>().GetMonitoringApi()
            .GetMessagesAsync(new MessageQueryDto { MessageType = MessageType.Publish, Name = topic, StatusName = status, CurrentPage = 0, PageSize = 50 });
        return page.Items?.Where(message => message.Name == topic).ToList() ?? [];
    }

    [Fact]
    public async Task Publish_without_bootstrapper_reports_Sent_with_prefixed_topic_and_id()
    {
        await using var provider = CapTestHost.BuildPublisherProvider(capOptions: options => options.TopicNamePrefix = "dev");

        var result = await CapTestHost.RunAsync(provider, RuntimeCatalog(), "publish", new { name = "orders.created", payload = new { orderId = 1 } });

        Assert.True(result.Succeeded, result.Error);
        var published = Assert.IsType<CapPublishResult>(result.Value);
        Assert.Equal("orders.created", published.Name);
        Assert.Equal("dev.orders.created", published.Topic);
        Assert.False(string.IsNullOrEmpty(published.MessageId));
        Assert.Equal(CapPublishStatus.Sent, published.Status);
        Assert.Null(published.Error);
        Assert.Single(provider.GetRequiredService<RecordingTransport>().Sent);
    }

    [Fact]
    public async Task Failing_sender_fails_operation_with_first_line_reason_and_row_Failed()
    {
        await using var provider = CapTestHost.BuildPublisherProvider(configure: services => services.AddSingleton<ITransport, FailingTransport>());

        var topic = $"orders.failing-{Guid.NewGuid():N}";

        var result = await CapTestHost.RunAsync(provider, RuntimeCatalog(), "publish", new { name = topic });

        Assert.False(result.Succeeded);
        Assert.Contains("ACCESS_REFUSED - Login was refused", result.Error);
        Assert.DoesNotContain("second line", result.Error);
        Assert.Contains(topic, result.Error);
        Assert.Single(await StoredMessagesAsync(provider, topic, "Failed"));
        Assert.Single(Assert.IsType<CapPublishEvents>(result.SideEffects["events"]).Failed);
    }

    [Fact]
    public async Task Failing_sender_exits_1_on_the_command_line()
    {
        await using var provider = CapTestHost.BuildPublisherProvider(configure: services => services.AddSingleton<ITransport, FailingTransport>());
        var adapter = new OperationCommandLineAdapter(RuntimeCatalog(), CapTestHost.CreateInvoker(provider), new JsonAgentOutputRenderer());

        var result = await adapter.ExecuteAsync(["cap", "publish", "--name", "orders.created", "--confirm"], TestContext.Current.CancellationToken);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("ACCESS_REFUSED", result.Error);
        Assert.Contains("\"Failed\"", result.Output);
    }

    [Fact]
    public async Task Disabled_publisher_fails_publish_without_storing()
    {
        await using var provider = CapTestHost.BuildPublisherProvider(runtime: options =>
        {
            options.Enabled = false;
            options.DisabledReason = "no broker";
        });

        var topic = $"orders.disabled-{Guid.NewGuid():N}";

        var result = await CapTestHost.RunAsync(provider, RuntimeCatalog(), "publish", new { name = topic });

        Assert.False(result.Succeeded);
        Assert.Contains("no broker", result.Error);
        Assert.Empty(await StoredMessagesAsync(provider, topic));
    }

    [Fact]
    public async Task Unreachable_probe_endpoint_fails_publish_without_storing()
    {
        var closed = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        closed.Start();
        var endpoint = closed.LocalEndpoint;
        closed.Stop();
        await using var provider = CapTestHost.BuildPublisherProvider(runtime: options => options.ProbeEndpoint = endpoint);
        var topic = $"orders.probe-{Guid.NewGuid():N}";

        var result = await CapTestHost.RunAsync(provider, RuntimeCatalog(), "publish", new { name = topic });

        Assert.False(result.Succeeded);
        Assert.Contains(endpoint.ToString()!, result.Error);
        Assert.Contains("Nothing was published", result.Error);
        Assert.Empty(await StoredMessagesAsync(provider, topic));
    }

    [Fact]
    public async Task Hanging_sender_times_out_with_stored_not_confirmed_sent()
    {
        await using var provider = CapTestHost.BuildPublisherProvider(
            runtime: options => options.FlushTimeout = TimeSpan.FromMilliseconds(200),
            configure: services => services.AddSingleton<ITransport, HangingTransport>());
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        var result = await CapTestHost.RunAsync(provider, RuntimeCatalog(TimeSpan.FromMilliseconds(200)), "publish", new { name = "orders.created" });

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2), $"took {stopwatch.Elapsed}");
        Assert.False(result.Succeeded);
        Assert.Contains("stored, not confirmed sent", result.Error);
    }

    [Fact]
    public async Task Timed_out_send_whose_row_is_already_Failed_reports_Failed()
    {
        var transport = new SlowFailingTransport(TimeSpan.FromMilliseconds(100));
        await using var provider = CapTestHost.BuildPublisherProvider(
            runtime: options => options.FlushTimeout = TimeSpan.FromMilliseconds(100),
            configure: services => services.AddSingleton<ITransport>(transport),
            capOptions: options => options.FailedRetryCount = 3);

        var result = await CapTestHost.RunAsync(provider, RuntimeCatalog(TimeSpan.FromSeconds(1)), "publish", new { name = "orders.created" });

        Assert.False(result.Succeeded);
        Assert.Contains("failed: NOT_ALLOWED - vhost not found", result.Error);
    }

    [Fact]
    public async Task Delayed_publish_reports_Scheduled_with_DelayedUntil()
    {
        await using var provider = CapTestHost.BuildPublisherProvider();

        var result = await CapTestHost.RunAsync(provider, RuntimeCatalog(), "publish", new { name = "orders.created", delaySeconds = 120 });

        Assert.True(result.Succeeded, result.Error);
        var published = Assert.IsType<CapPublishResult>(result.Value);
        Assert.Equal(CapPublishStatus.Scheduled, published.Status);
        Assert.NotNull(published.DelayedUntil);
        Assert.True(published.DelayedUntil > DateTimeOffset.UtcNow.AddSeconds(100));
    }

    [Fact]
    public async Task Publish_without_the_runtime_on_an_unstarted_CAP_fails_as_not_confirmed_sent()
    {
        await using var provider = CapTestHost.BuildProvider();

        var result = await CapTestHost.RunAsync(provider, RuntimeCatalog(), "publish", new { name = "orders.created" });

        Assert.False(result.Succeeded);
        Assert.Contains("stored, not confirmed sent", result.Error);
        Assert.Contains("AddAgentSurfaceCapPublisher", result.Error);
    }
}

internal sealed class SlowFailingTransport(TimeSpan delay) : ITransport
{
    public BrokerAddress BrokerAddress { get; } = new("slow", "localhost");

    public async Task<OperateResult> SendAsync(TransportMessage message)
    {
        await Task.Delay(delay);
        return OperateResult.Failed(new InvalidOperationException("NOT_ALLOWED - vhost not found\ndetails"));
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
