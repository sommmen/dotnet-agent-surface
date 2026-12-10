using System.Diagnostics;
using DotNetAgentSurface.CommandLine;
using DotNetAgentSurface.Core;
using DotNetCore.CAP;
using DotNetCore.CAP.Internal;
using DotNetCore.CAP.Messages;
using DotNetCore.CAP.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Savorboard.CAP.InMemoryMessageQueue;

namespace DotNetAgentSurface.Cap.Tests.Unit;

public sealed class CapPublisherRuntimeTests
{
    private const string PublishingOperation = "place-order";

    private static OperationCatalog PublishingCatalog(Func<ICapPublisher, Task>? publish = null) =>
        new OperationCatalogBuilder()
            .Add(
                PublishingOperation,
                "Places an order and publishes orders.created.",
                async (IServiceProvider services, CancellationToken cancellationToken) =>
                {
                    var publisher = services.GetRequiredService<ICapPublisher>();
                    if (publish is null)
                    {
                        await publisher.PublishAsync("orders.created", new OrderCreated { OrderId = 7 }, cancellationToken: cancellationToken);
                    }
                    else
                    {
                        await publish(publisher);
                    }

                    return "placed";
                })
            .Build();

    private static CapPublishEvents Events(OperationInvocationResult result) =>
        Assert.IsType<CapPublishEvents>(Assert.Contains("events", result.SideEffects));

    [Fact]
    public async Task Side_effect_publish_in_any_operation_appears_in_result_SideEffects_events_as_Sent()
    {
        await using var provider = CapTestHost.BuildPublisherProvider(capOptions: options => options.TopicNamePrefix = "dev");

        var result = await CapTestHost.RunAsync(provider, PublishingCatalog(), PublishingOperation);

        Assert.True(result.Succeeded, result.Error);
        var sent = Assert.Single(Events(result).Published);
        Assert.Equal(CapPublishStatus.Sent, sent.Status);
        Assert.Equal("dev.orders.created", sent.Topic);
        Assert.False(string.IsNullOrEmpty(sent.MessageId));
        Assert.Empty(Events(result).Failed);
        Assert.Empty(Events(result).Pending);
    }

    [Fact]
    public async Task Operation_without_publishes_gets_no_side_effects()
    {
        await using var provider = CapTestHost.BuildPublisherProvider();
        var catalog = new OperationCatalogBuilder().Add("noop", "Does nothing.", () => "ok").Build();

        var result = await CapTestHost.RunAsync(provider, catalog, "noop");

        Assert.True(result.Succeeded, result.Error);
        Assert.Empty(result.SideEffects);
    }

    [Fact]
    public async Task Publish_from_a_host_whose_hosted_services_never_started_is_Sent()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddCap(options =>
        {
            options.UseInMemoryStorage();
            options.UseInMemoryMessageQueue();
        });
        builder.Services.AddSingleton<ITransport, RecordingTransport>();
        builder.Services.AddAgentSurfaceCapPublisher(o => { o.Enabled = true; o.DisabledReason = null; o.FlushTimeout = TimeSpan.FromSeconds(5); });
        using var host = builder.Build();

        var result = await CapTestHost.RunAsync(host.Services, PublishingCatalog(), PublishingOperation);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(CapPublishStatus.Sent, Assert.Single(Events(result).Published).Status);
    }

    [Fact]
    public async Task Publisher_runtime_never_starts_consumers()
    {
        var register = new SpyConsumerRegister();
        await using var provider = CapTestHost.BuildPublisherProvider(configure: services => services.AddSingleton<IConsumerRegister>(register));

        var result = await CapTestHost.RunAsync(provider, PublishingCatalog(), PublishingOperation);

        Assert.True(result.Succeeded, result.Error);
        Assert.All(provider.GetServices<IHostedService>().OfType<BackgroundService>(), service => Assert.Null(service.ExecuteTask));
        Assert.Equal(CapPublishStatus.Sent, Assert.Single(Events(result).Published).Status);
        Assert.Single(provider.GetRequiredService<RecordingTransport>().Sent);
        Assert.Equal(0, register.StartCount);
        Assert.Empty(provider.GetRequiredService<RecordingSink>().Received);
    }

    [Fact]
    public async Task Failing_transport_reports_Failed_with_the_first_line_of_the_reason()
    {
        await using var provider = CapTestHost.BuildPublisherProvider(configure: services => services.AddSingleton<ITransport, FailingTransport>());

        var result = await CapTestHost.RunAsync(provider, PublishingCatalog(), PublishingOperation);

        Assert.True(result.Succeeded, result.Error);
        var failed = Assert.Single(Events(result).Failed);
        Assert.Equal(CapPublishStatus.Failed, failed.Status);
        Assert.Equal("ACCESS_REFUSED - Login was refused", failed.Error);
    }

    [Fact]
    public async Task Uncommitted_transactional_publish_is_Pending_as_Stored()
    {
        await using var provider = CapTestHost.BuildPublisherProvider();
        var dispatcher = provider.GetRequiredService<IDispatcher>();
        var catalog = PublishingCatalog(async publisher =>
        {
            using var transaction = new UncommittedTransaction(dispatcher) { AutoCommit = false };
            publisher.Transaction = transaction;
            try
            {
                await publisher.PublishAsync("orders.created", new OrderCreated { OrderId = 9 });
                await transaction.RollbackAsync();
            }
            finally
            {
                publisher.Transaction = null;
            }
        });

        var result = await CapTestHost.RunAsync(provider, catalog, PublishingOperation);

        Assert.True(result.Succeeded, result.Error);
        var pending = Assert.Single(Events(result).Pending);
        Assert.Equal(CapPublishStatus.Stored, pending.Status);
        Assert.Empty(Events(result).Published);
    }

    [Fact]
    public async Task Committed_transactional_publish_is_Sent()
    {
        await using var provider = CapTestHost.BuildPublisherProvider();
        var dispatcher = provider.GetRequiredService<IDispatcher>();
        var catalog = PublishingCatalog(async publisher =>
        {
            using var transaction = new UncommittedTransaction(dispatcher) { AutoCommit = false };
            publisher.Transaction = transaction;
            try
            {
                await publisher.PublishAsync("orders.created", new OrderCreated { OrderId = 10 });
                await transaction.CommitAsync();
            }
            finally
            {
                publisher.Transaction = null;
            }
        });

        var result = await CapTestHost.RunAsync(provider, catalog, PublishingOperation);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(CapPublishStatus.Sent, Assert.Single(Events(result).Published).Status);
    }

    [Fact]
    public async Task Disabled_runtime_reports_skipped_with_reason_without_throwing()
    {
        await using var provider = CapTestHost.BuildPublisherProvider(runtime: options =>
        {
            options.Enabled = false;
            options.DisabledReason = "no broker configured";
        });

        var result = await CapTestHost.RunAsync(provider, PublishingCatalog(), PublishingOperation);

        Assert.True(result.Succeeded, result.Error);
        var skipped = Assert.Single(Events(result).Pending);
        Assert.Equal(CapPublishStatus.Skipped, skipped.Status);
        Assert.Equal("no broker configured", skipped.Error);
        var tracker = provider.GetRequiredService<ICapPublishOutcomeTracker>();
        Assert.False(tracker.IsEnabled);
        Assert.Equal("no broker configured", tracker.DisabledReason);
    }

    [Fact]
    public async Task Disabled_runtime_stores_nothing_so_no_retry_processor_can_send_it_later()
    {
        await using var provider = CapTestHost.BuildPublisherProvider(
            runtime: options =>
            {
                options.Enabled = false;
                options.DisabledReason = "no broker configured";
            },
            capOptions: options => options.TopicNamePrefix = "dev");
        var topic = $"orders.disabled-{Guid.NewGuid():N}";
        var catalog = PublishingCatalog(async publisher =>
        {
            await publisher.PublishAsync(topic, new OrderCreated { OrderId = 20 });
            await publisher.PublishDelayAsync(TimeSpan.FromMinutes(5), topic, new OrderCreated { OrderId = 21 });
        });

        var result = await CapTestHost.RunAsync(provider, catalog, PublishingOperation);

        Assert.True(result.Succeeded, result.Error);
        var skipped = Events(result).Pending;
        Assert.Equal(2, skipped.Count);
        Assert.All(skipped, item =>
        {
            Assert.Equal(CapPublishStatus.Skipped, item.Status);
            Assert.Equal($"dev.{topic}", item.Topic);
            Assert.Equal("no broker configured", item.Error);
            Assert.False(string.IsNullOrEmpty(item.MessageId));
        });
        var stored = await provider.GetRequiredService<DotNetCore.CAP.Persistence.IDataStorage>().GetMonitoringApi()
            .GetMessagesAsync(new DotNetCore.CAP.Monitoring.MessageQueryDto { MessageType = MessageType.Publish, CurrentPage = 0, PageSize = 50 });
        Assert.DoesNotContain(stored.Items ?? [], message => message.Name.EndsWith(topic, StringComparison.Ordinal));
        Assert.Empty(provider.GetRequiredService<RecordingTransport>().Sent);
    }

    [Fact]
    public async Task Unreachable_probe_endpoint_skips_quickly_with_the_reason_and_stores_nothing()
    {
        var closed = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        closed.Start();
        var endpoint = (System.Net.IPEndPoint)closed.LocalEndpoint;
        closed.Stop();
        await using var provider = CapTestHost.BuildPublisherProvider(runtime: options =>
        {
            options.ProbeEndpoint = endpoint;
            options.ProbeTimeout = TimeSpan.FromSeconds(2);
        });
        var topic = $"orders.probe-{Guid.NewGuid():N}";
        var stopwatch = Stopwatch.StartNew();

        var result = await CapTestHost.RunAsync(provider, PublishingCatalog(publisher => publisher.PublishAsync(topic, new OrderCreated { OrderId = 30 })), PublishingOperation);

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(4), $"took {stopwatch.Elapsed}");
        Assert.True(result.Succeeded, result.Error);
        var skipped = Assert.Single(Events(result).Pending);
        Assert.Equal(CapPublishStatus.Skipped, skipped.Status);
        Assert.Contains(endpoint.ToString(), skipped.Error);
        var stored = await provider.GetRequiredService<DotNetCore.CAP.Persistence.IDataStorage>().GetMonitoringApi()
            .GetMessagesAsync(new DotNetCore.CAP.Monitoring.MessageQueryDto { MessageType = MessageType.Publish, CurrentPage = 0, PageSize = 50 });
        Assert.DoesNotContain(stored.Items ?? [], message => message.Name.EndsWith(topic, StringComparison.Ordinal));
        Assert.Empty(provider.GetRequiredService<RecordingTransport>().Sent);
    }

    [Fact]
    public async Task A_failing_deep_probe_skips_the_publish_with_its_reason_and_stores_nothing()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        await using var provider = CapTestHost.BuildPublisherProvider(runtime: options =>
        {
            options.ProbeEndpoint = listener.LocalEndpoint;
            options.ProbeAsync = _ => Task.FromResult<string?>("the broker refused the credentials\nsecond line is dropped");
        });
        var topic = $"orders.deep-probe-{Guid.NewGuid():N}";

        var result = await CapTestHost.RunAsync(provider, PublishingCatalog(publisher => publisher.PublishAsync(topic, new OrderCreated { OrderId = 31 })), PublishingOperation);

        Assert.True(result.Succeeded, result.Error);
        var skipped = Assert.Single(Events(result).Pending);
        Assert.Equal(CapPublishStatus.Skipped, skipped.Status);
        Assert.Equal("the broker refused the credentials", skipped.Error);
        Assert.Empty(provider.GetRequiredService<RecordingTransport>().Sent);
    }

    [Fact]
    public async Task A_deep_probe_that_hangs_or_throws_is_bounded_and_reported()
    {
        await using var hanging = CapTestHost.BuildPublisherProvider(runtime: options =>
        {
            options.ProbeTimeout = TimeSpan.FromMilliseconds(300);
            options.ProbeAsync = async token => { await Task.Delay(Timeout.Infinite, token); return null; };
        });
        var stopwatch = Stopwatch.StartNew();
        var timedOut = await CapTestHost.RunAsync(hanging, PublishingCatalog(), PublishingOperation);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(4), $"took {stopwatch.Elapsed}");
        Assert.Contains("did not answer the probe", Assert.Single(Events(timedOut).Pending).Error);

        await using var throwing = CapTestHost.BuildPublisherProvider(runtime: options => options.ProbeAsync = _ => throw new InvalidOperationException("boom"));
        var failed = await CapTestHost.RunAsync(throwing, PublishingCatalog(), PublishingOperation);
        Assert.Contains("boom", Assert.Single(Events(failed).Pending).Error);
    }

    [Fact]
    public async Task A_deep_probe_that_ignores_its_cancellation_token_still_cannot_block_publishing()
    {
        var never = new TaskCompletionSource<string?>();
        await using var provider = CapTestHost.BuildPublisherProvider(runtime: options =>
        {
            options.ProbeTimeout = TimeSpan.FromMilliseconds(300);
            options.ProbeAsync = _ => never.Task;
        });
        var stopwatch = Stopwatch.StartNew();

        var result = await CapTestHost.RunAsync(provider, PublishingCatalog(), PublishingOperation);

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(4), $"took {stopwatch.Elapsed}");
        Assert.True(result.Succeeded, result.Error);
        Assert.Contains("did not answer the probe", Assert.Single(Events(result).Pending).Error);
        never.SetResult(null);
    }
    [Fact]
    public async Task A_passing_deep_probe_publishes_normally_and_runs_once()
    {
        var calls = 0;
        await using var provider = CapTestHost.BuildPublisherProvider(runtime: options => options.ProbeAsync = _ => { calls++; return Task.FromResult<string?>(null); });

        await CapTestHost.RunAsync(provider, PublishingCatalog(), PublishingOperation);
        var second = await CapTestHost.RunAsync(provider, PublishingCatalog(), PublishingOperation);

        Assert.Equal(CapPublishStatus.Sent, Assert.Single(Events(second).Published).Status);
        Assert.Equal(1, calls);
    }
    [Fact]
    public async Task Reachable_probe_endpoint_publishes_normally()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = listener.LocalEndpoint;
        await using var provider = CapTestHost.BuildPublisherProvider(runtime: options => options.ProbeEndpoint = endpoint);

        var result = await CapTestHost.RunAsync(provider, PublishingCatalog(), PublishingOperation);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(CapPublishStatus.Sent, Assert.Single(Events(result).Published).Status);
    }

    [Fact]
    public async Task Disabled_runtime_skips_a_transactional_publish_without_storing()
    {
        await using var provider = CapTestHost.BuildPublisherProvider(runtime: options => options.Enabled = false);
        var topic = $"orders.disabled-{Guid.NewGuid():N}";
        var dispatcher = provider.GetRequiredService<IDispatcher>();
        var catalog = PublishingCatalog(async publisher =>
        {
            using var transaction = new UncommittedTransaction(dispatcher) { AutoCommit = false };
            publisher.Transaction = transaction;
            try
            {
                await publisher.PublishAsync(topic, new OrderCreated { OrderId = 22 });
                await transaction.CommitAsync();
            }
            finally
            {
                publisher.Transaction = null;
            }
        });

        var result = await CapTestHost.RunAsync(provider, catalog, PublishingOperation);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(CapPublishStatus.Skipped, Assert.Single(Events(result).Pending).Status);
        var stored = await provider.GetRequiredService<DotNetCore.CAP.Persistence.IDataStorage>().GetMonitoringApi()
            .GetMessagesAsync(new DotNetCore.CAP.Monitoring.MessageQueryDto { MessageType = MessageType.Publish, CurrentPage = 0, PageSize = 50 });
        Assert.DoesNotContain(stored.Items ?? [], message => message.Name.EndsWith(topic, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Delayed_publish_is_reported_as_Scheduled_with_DelayedUntil()
    {
        await using var provider = CapTestHost.BuildPublisherProvider();
        var catalog = PublishingCatalog(publisher => publisher.PublishDelayAsync(TimeSpan.FromMinutes(5), "orders.created", new OrderCreated { OrderId = 11 }));

        var result = await CapTestHost.RunAsync(provider, catalog, PublishingOperation);

        Assert.True(result.Succeeded, result.Error);
        var scheduled = Assert.Single(Events(result).Published);
        Assert.Equal(CapPublishStatus.Scheduled, scheduled.Status);
        Assert.NotNull(scheduled.DelayedUntil);
        Assert.True(scheduled.DelayedUntil > DateTimeOffset.UtcNow.AddMinutes(4));
    }

    [Fact]
    public async Task Hanging_transport_leaves_the_event_Pending_within_the_flush_timeout()
    {
        await using var provider = CapTestHost.BuildPublisherProvider(
            runtime: options => options.FlushTimeout = TimeSpan.FromMilliseconds(300),
            configure: services => services.AddSingleton<ITransport, HangingTransport>());
        var stopwatch = Stopwatch.StartNew();

        var result = await CapTestHost.RunAsync(provider, PublishingCatalog(), PublishingOperation);

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3), $"took {stopwatch.Elapsed}");
        Assert.True(result.Succeeded, result.Error);
        var pending = Assert.Single(Events(result).Pending);
        Assert.Equal(CapPublishStatus.Stored, pending.Status);
        Assert.Contains("not confirmed sent", pending.Error);
    }

    [Fact]
    public async Task FlushAsync_and_disposal_return_within_their_timeout_with_a_hanging_transport()
    {
        var provider = CapTestHost.BuildPublisherProvider(
            runtime: options => options.FlushTimeout = TimeSpan.FromMilliseconds(300),
            configure: services => services.AddSingleton<ITransport, HangingTransport>());
        var stopwatch = new Stopwatch();
        try
        {
            var publisher = provider.GetRequiredService<ICapPublisher>();
            var tracker = provider.GetRequiredService<ICapPublishOutcomeTracker>();
            await publisher.PublishAsync("orders.created", new OrderCreated { OrderId = 12 }, cancellationToken: TestContext.Current.CancellationToken);

            stopwatch.Start();
            var flushed = await tracker.FlushAsync(TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"flush took {stopwatch.Elapsed}");
            Assert.Equal(CapPublishStatus.Stored, Assert.Single(flushed.Pending).Status);
        }
        catch
        {
            await provider.DisposeAsync();
            throw;
        }

        stopwatch.Restart();
        await provider.DisposeAsync();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2), $"dispose took {stopwatch.Elapsed}");
    }

    [Fact]
    public async Task WaitForOutcomeAsync_returns_the_Sent_outcome_for_a_message_id()
    {
        await using var provider = CapTestHost.BuildPublisherProvider();
        var publisher = provider.GetRequiredService<ICapPublisher>();
        var headers = new Dictionary<string, string?>();
        await publisher.PublishAsync("orders.created", new OrderCreated { OrderId = 13 }, headers, TestContext.Current.CancellationToken);

        var outcome = await provider.GetRequiredService<ICapPublishOutcomeTracker>()
            .WaitForOutcomeAsync(headers[Headers.MessageId]!, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.NotNull(outcome);
        Assert.Equal(CapPublishStatus.Sent, outcome.Status);
    }

    [Fact]
    public async Task Cli_prints_side_effect_events_on_stdout()
    {
        await using var provider = CapTestHost.BuildPublisherProvider();
        var adapter = new OperationCommandLineAdapter(PublishingCatalog(), CapTestHost.CreateInvoker(provider), new JsonAgentOutputRenderer());

        var result = await adapter.ExecuteAsync([PublishingOperation], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.ExitCode);
        Assert.StartsWith("placed", result.Output);
        Assert.Contains("\"events\"", result.Output);
        Assert.Contains("\"Sent\"", result.Output);
        Assert.Contains("orders.created", result.Output);
    }

    [Fact]
    public void AddAgentSurfaceCapPublisher_before_AddCap_throws()
    {
        var services = new ServiceCollection();

        var exception = Assert.Throws<InvalidOperationException>(() => services.AddAgentSurfaceCapPublisher());

        Assert.Contains("AddCap", exception.Message);
    }

    [Fact]
    public async Task AddAgentSurfaceCapPublisher_twice_decorates_once()
    {
        await using var provider = CapTestHost.BuildPublisherProvider(configure: services => services.AddAgentSurfaceCapPublisher());

        var result = await CapTestHost.RunAsync(provider, PublishingCatalog(), PublishingOperation);

        Assert.True(result.Succeeded, result.Error);
        Assert.Single(Events(result).Published);
        Assert.Single(provider.GetServices<IOperationInvocationFilter>());
    }
}


