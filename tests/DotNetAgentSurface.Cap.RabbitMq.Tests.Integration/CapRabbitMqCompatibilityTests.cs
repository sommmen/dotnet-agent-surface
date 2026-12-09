using System.Collections.Concurrent;
using System.Text.Json;
using DotNetAgentSurface.Core;
using DotNetCore.CAP;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DotNetAgentSurface.Cap.RabbitMq.Tests.Integration;

/// <summary>
/// Opt-in suite that publishes through a real RabbitMQ broker. It only runs when
/// <c>DOTNETAGENTSURFACE_CAP_RABBITMQ_URI</c> holds an AMQP URI; otherwise every test is skipped, keeping the default
/// <c>dotnet test</c> run broker- and credential-free. It uses a dedicated exchange and per-run group and topic names,
/// so it neither consumes nor disturbs other messages on the broker.
/// </summary>
public sealed class CapRabbitMqCompatibilityTests
{
    public const string UriEnvironmentVariable = "DOTNETAGENTSURFACE_CAP_RABBITMQ_URI";

    private const string Exchange = "dotnet-agent-surface.e2e";

    [Fact]
    public async Task Publishing_through_the_catalog_reaches_a_subscriber_over_RabbitMQ_and_the_consumer_runs_directly()
    {
        var uri = Environment.GetEnvironmentVariable(UriEnvironmentVariable);
        Assert.SkipWhen(
            string.IsNullOrWhiteSpace(uri),
            $"Set {UriEnvironmentVariable} to an AMQP URI to run the opt-in CAP RabbitMQ suite.");
        var brokerUri = new Uri(uri);

        var unique = Guid.NewGuid().ToString("N");
        var topic = $"dotnet-agent-surface.e2e.{unique}";
        var received = new ConcurrentQueue<int>();
        var publishedOrderId = Random.Shared.Next(1_000, 1_000_000);
        var directOrderId = publishedOrderId + 1;

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(received);
        services.AddTransient<ICapSubscribe, E2ESubscriber>();
        services.AddCap(options =>
        {
            options.UseInMemoryStorage();
            options.DefaultGroupName = $"dotnet-agent-surface-e2e-{unique}";
            options.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
            options.UseRabbitMQ(rabbit =>
            {
                rabbit.ExchangeName = Exchange;
                rabbit.QueueOptions.Durable = false;
                rabbit.QueueOptions.AutoDelete = true;
                rabbit.QueueArguments.MessageTTL = 60_000;
                rabbit.ConnectionFactoryOptions = factory => factory.Uri = brokerUri;
            });
        });

        await using var provider = services.BuildServiceProvider();
        var hosted = provider.GetServices<IHostedService>().ToArray();
        var started = new List<IHostedService>();

        try
        {
            foreach (var service in hosted)
            {
                await service.StartAsync(TestContext.Current.CancellationToken);
                started.Add(service);
            }

            var catalog = new OperationCatalogBuilder()
                .AddCapPublishOperation()
                .AddCapConsumerRunnerOperations()
                .Build();
            var invoker = new OperationInvoker(provider, policies: [new DangerousOperationConfirmationPolicy()]);

            var publishOperation = catalog.Operations.Single(operation => operation.Name == "publish-cap-message");
            await PublishUntilReceivedAsync(
                async () =>
                {
                    var publish = await invoker.InvokeAsync(
                        publishOperation,
                        Inputs(new { name = topic, payload = new { orderId = publishedOrderId } }),
                        TestContext.Current.CancellationToken,
                        OperationConfirmation.Confirmed);
                    Assert.True(publish.Succeeded, publish.Error);
                },
                received,
                publishedOrderId,
                TimeSpan.FromSeconds(60));

            var run = await invoker.InvokeAsync(
                catalog.Operations.Single(operation => operation.Name == "run-cap-consumer"),
                Inputs(new { topic, payload = new { orderId = directOrderId } }),
                TestContext.Current.CancellationToken,
                OperationConfirmation.Confirmed);

            Assert.True(run.Succeeded, run.Error);
            Assert.Contains(directOrderId, received);
        }
        finally
        {
            using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            foreach (var service in Enumerable.Reverse(started))
            {
                try
                {
                    await service.StopAsync(stopTimeout.Token);
                }
                catch (Exception)
                {
                    // Keep stopping the remaining services so their broker connections are released.
                }
            }
        }
    }

    [Fact]
    public async Task Publisher_runtime_reports_Sent_over_RabbitMQ_without_starting_CAP()
    {
        var brokerUri = RequireBrokerUri();

        var result = await PublishThroughRuntimeAsync(brokerUri);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(CapPublishStatus.Sent, Assert.IsType<CapPublishResult>(result.Value).Status);
    }

    [Fact]
    public async Task Bad_credentials_report_Failed_ACCESS_REFUSED()
    {
        var brokerUri = new UriBuilder(RequireBrokerUri()) { Password = $"wrong-{Guid.NewGuid():N}" }.Uri;

        var result = await PublishThroughRuntimeAsync(brokerUri);

        Assert.False(result.Succeeded);
        Assert.Contains("failed:", result.Error);
        Assert.Contains("ACCESS_REFUSED", result.Error);
    }

    [Fact]
    public async Task Missing_vhost_reports_Failed()
    {
        var brokerUri = new UriBuilder(RequireBrokerUri()) { Path = $"/no-such-vhost-{Guid.NewGuid():N}" }.Uri;

        var result = await PublishThroughRuntimeAsync(brokerUri);

        Assert.False(result.Succeeded);
        Assert.Contains("failed:", result.Error);
        Assert.Matches("NOT_ALLOWED|vhost", result.Error);
    }

    private static Uri RequireBrokerUri()
    {
        var uri = Environment.GetEnvironmentVariable(UriEnvironmentVariable);
        Assert.SkipWhen(
            string.IsNullOrWhiteSpace(uri),
            $"Set {UriEnvironmentVariable} to an AMQP URI to run the opt-in CAP RabbitMQ suite.");
        return new Uri(uri);
    }

    private static async Task<OperationInvocationResult> PublishThroughRuntimeAsync(Uri brokerUri)
    {
        var unique = Guid.NewGuid().ToString("N");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCap(options =>
        {
            options.UseInMemoryStorage();
            options.DefaultGroupName = $"dotnet-agent-surface-e2e-{unique}";
            options.UseRabbitMQ(rabbit =>
            {
                rabbit.ExchangeName = Exchange;
                rabbit.ConnectionFactoryOptions = factory => factory.Uri = brokerUri;
            });
        });
        services.AddAgentSurfaceCapPublisher(o => o.FlushTimeout = TimeSpan.FromSeconds(5));

        await using var provider = services.BuildServiceProvider();
        var catalog = new OperationCatalogBuilder()
            .AddCapPublishOperation(o => o.SendTimeout = TimeSpan.FromSeconds(30))
            .Build();
        var invokerOptions = new OperationInvokerOptions();
        foreach (var filter in provider.GetServices<IOperationInvocationFilter>())
        {
            invokerOptions.Filters.Add(filter);
        }

        var invoker = new OperationInvoker(provider, policies: [new DangerousOperationConfirmationPolicy()], options: invokerOptions);
        return await invoker.InvokeAsync(
            catalog.Operations.Single(operation => operation.Name == "publish-cap-message"),
            Inputs(new { name = $"dotnet-agent-surface.e2e.runtime.{unique}", payload = new { orderId = 1 } }),
            TestContext.Current.CancellationToken,
            OperationConfirmation.Confirmed);
    }

    private static IReadOnlyDictionary<string, JsonElement> Inputs(object value) =>
        JsonSerializer.SerializeToElement(value).EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone());

    // CAP binds the subscriber queue asynchronously after StartAsync and exposes no readiness signal, and a message
    // published to an unbound exchange is dropped, so keep publishing until the subscriber has seen it.
    private static async Task PublishUntilReceivedAsync(Func<Task> publish, ConcurrentQueue<int> received, int orderId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            await publish();

            var attemptEnds = DateTime.UtcNow + TimeSpan.FromSeconds(1);
            while (DateTime.UtcNow < attemptEnds)
            {
                if (received.Contains(orderId))
                {
                    return;
                }

                await Task.Delay(100, TestContext.Current.CancellationToken);
            }
        }

        throw new TimeoutException($"The subscriber did not receive order {orderId} from RabbitMQ.");
    }
}
public sealed class E2EOrder
{
    public int OrderId { get; set; }
}

public sealed class E2ESubscriber(ConcurrentQueue<int> received) : ICapSubscribe
{
    [CapSubscribe("dotnet-agent-surface.e2e.#")]
    public void OnOrder(E2EOrder order) => received.Enqueue(order.OrderId);
}
