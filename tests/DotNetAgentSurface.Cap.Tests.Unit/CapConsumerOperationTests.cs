using System.Reflection;
using System.Text.Json;
using DotNetAgentSurface.CommandLine;
using DotNetAgentSurface.Core;
using DotNetCore.CAP;
using DotNetCore.CAP.Filter;
using DotNetCore.CAP.Internal;
using Microsoft.Extensions.DependencyInjection;

namespace DotNetAgentSurface.Cap.Tests.Unit;

public sealed class CapConsumerOperationTests
{
    private static readonly Assembly[] TestAssembly = [typeof(CapTestHost).Assembly];

    private static OperationCatalog BuildCatalog(Action<CapConsumerRegistrationOptions>? configure = null) =>
        new OperationCatalogBuilder().AddCapConsumerOperations(TestAssembly, configure).Build();

    [Fact]
    public void Discovery_registers_one_typed_operation_per_subscribed_topic()
    {
        var catalog = BuildCatalog();

        var operation = CapTestHost.Operation(catalog, "run-cap-consumer-orders-created");
        Assert.Equal("CAP consumers", operation.Category);
        Assert.Equal(AgentSafetyLevel.Confirm, operation.SafetyLevel);
        Assert.Contains("OrderSubscriber", operation.Description);
        var properties = CapTestHost.InputSchema(operation);
        Assert.Equal(["headers", "payload"], properties.EnumerateObject().Select(property => property.Name).Order());
        Assert.True(properties.GetProperty("payload").GetProperty("properties").TryGetProperty("orderId", out _));
        Assert.Contains(catalog.Operations, candidate => candidate.Name == "run-cap-consumer-multi-one");
        Assert.Contains(catalog.Operations, candidate => candidate.Name == "run-cap-consumer-multi-two");
    }

    [Fact]
    public void Discovery_applies_the_class_prefix_for_partial_attributes()
    {
        var catalog = BuildCatalog();

        Assert.Contains(catalog.Operations, operation => operation.Name == "run-cap-consumer-billing-invoice-paid");
    }

    [Fact]
    public void Discovery_registers_consumers_without_a_payload_without_a_payload_input()
    {
        var catalog = BuildCatalog();

        var operation = CapTestHost.Operation(catalog, "run-cap-consumer-maintenance-ping");
        Assert.DoesNotContain("payload", CapTestHost.InputSchema(operation).EnumerateObject().Select(property => property.Name));
    }

    [Fact]
    public void Discovery_orders_operations_deterministically()
    {
        var first = BuildCatalog().Operations.Select(operation => operation.Name).ToArray();
        var second = BuildCatalog().Operations.Select(operation => operation.Name).ToArray();

        Assert.Equal(first, second);
        Assert.Equal(first.Order(StringComparer.Ordinal), first);
    }

    [Fact]
    public void Discovered_topics_match_the_topics_CAP_itself_selects()
    {
        using var provider = CapTestHost.BuildProvider();
        var capTopics = provider.GetRequiredService<IConsumerServiceSelector>()
            .SelectCandidates()
            .Select(candidate => candidate.TopicName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Ordinal)
            .ToArray();

        var ours = new List<string>();
        BuildCatalog(options =>
        {
            options.IncludeControllers = true;
            options.Exclude = descriptor =>
            {
                ours.Add(descriptor.Topic);
                return false;
            };
        });

        Assert.Equal(capTopics, ours.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Wildcard_and_ambiguous_consumers_are_skipped_and_reported()
    {
        ICollection<CapConsumerDiscoveryReport> reports = [];
        var catalog = BuildCatalog(options => reports = options.DiscoveryReports);

        Assert.DoesNotContain(catalog.Operations, operation => operation.Name.Contains("audit"));
        Assert.DoesNotContain(catalog.Operations, operation => operation.Name.Contains("bad-two"));
        Assert.Contains(reports, report => report.ConsumerType == typeof(WildcardSubscriber) && report.Disposition == CapConsumerDiscoveryDisposition.Skipped && report.Message.Contains("run-cap-consumer"));
        Assert.Contains(reports, report => report.ConsumerType == typeof(AmbiguousSubscriber) && report.Disposition == CapConsumerDiscoveryDisposition.Skipped);
        Assert.Contains(reports, report => report.ConsumerType == typeof(OrderSubscriber) && report.Disposition == CapConsumerDiscoveryDisposition.Registered && report.OperationName == "run-cap-consumer-orders-created");
    }
    [Fact]
    public void StrictValidation_throws_for_consumers_that_cannot_be_registered()
    {
        Assert.Throws<InvalidOperationException>(() => BuildCatalog(options => options.StrictValidation = true));
    }

    [Fact]
    public void Two_consumers_on_the_same_topic_get_distinct_names()
    {
        var catalog = BuildCatalog();

        Assert.Contains(catalog.Operations, operation => operation.Name == "run-cap-consumer-orders-created");
        Assert.Contains(catalog.Operations, operation => operation.Name == "run-cap-consumer-orders-created-shadow-order-subscriber");
    }

    [Fact]
    public void NameFactory_Enrich_and_Exclude_are_honoured_and_the_dangerous_floor_holds()
    {
        var catalog = BuildCatalog(options =>
        {
            options.SafetyLevel = AgentSafetyLevel.Dangerous;
            options.Category = "Handlers";
            options.NameFactory = descriptor => $"replay-{descriptor.Topic.Replace('.', '-')}";
            options.Exclude = descriptor => descriptor.ConsumerType != typeof(OrderSubscriber);
            options.Enrich = (_, metadata) =>
            {
                metadata.SafetyLevel = AgentSafetyLevel.Safe;
                metadata.Aliases.Add("replay-order");
                metadata.Description = "Replays an order.";
            };
        });

        var operation = Assert.Single(catalog.Operations);
        Assert.Equal("replay-orders-created", operation.Name);
        Assert.Equal("Handlers", operation.Category);
        Assert.Equal(AgentSafetyLevel.Dangerous, operation.SafetyLevel);
        Assert.Equal("Replays an order.", operation.Description);
        Assert.Contains("replay-order", operation.Aliases);
    }

    [Fact]
    public void Controllers_are_ignored_unless_IncludeControllers_is_set()
    {
        Assert.DoesNotContain(BuildCatalog().Operations, operation => operation.Name == "run-cap-consumer-legacy-orders");
        Assert.Contains(BuildCatalog(options => options.IncludeControllers = true).Operations, operation => operation.Name == "run-cap-consumer-legacy-orders");
    }

    [Fact]
    public async Task Running_a_consumer_deserializes_the_payload_and_invokes_the_handler_in_a_fresh_scope()
    {
        using var provider = CapTestHost.BuildProvider();
        var catalog = BuildCatalog();
        var sink = provider.GetRequiredService<RecordingSink>();

        var first = await CapTestHost.RunAsync(provider, catalog, "run-cap-consumer-orders-created", new { payload = new { orderId = 7, customer = "contoso" } });
        var second = await CapTestHost.RunAsync(provider, catalog, "run-cap-consumer-orders-created", new { payload = new { orderId = 8 } });

        Assert.True(first.Succeeded, first.Error);
        Assert.True(second.Succeeded, second.Error);
        var received = sink.Received.ToArray();
        Assert.Equal([7, 8], received.Select(item => item.OrderId));
        Assert.Equal("contoso", received[0].Customer);
        Assert.NotEqual(received[0].ScopeId, received[1].ScopeId);
    }

    [Fact]
    public async Task Running_a_consumer_binds_CapHeader_and_the_cancellation_token()
    {
        using var provider = CapTestHost.BuildProvider();
        var catalog = BuildCatalog();
        using var cancellation = new CancellationTokenSource();

        var result = await CapTestHost.CreateInvoker(provider).InvokeAsync(
            CapTestHost.Operation(catalog, "run-cap-consumer-orders-created"),
            CapTestHost.Inputs(new { payload = new { orderId = 1 }, headers = new Dictionary<string, string> { ["x-tenant"] = "a" } }),
            cancellation.Token,
            OperationConfirmation.Confirmed);

        Assert.True(result.Succeeded, result.Error);
        var received = Assert.Single(provider.GetRequiredService<RecordingSink>().Received);
        Assert.Equal("a", received.Tenant);
        Assert.Equal("orders.created", received.MessageName);
        Assert.Equal(cancellation.Token, received.Token);
    }

    [Fact]
    public async Task Running_a_consumer_returns_the_result_and_never_publishes_the_callback()
    {
        var publisher = new RecordingPublisher();
        using var provider = CapTestHost.BuildProvider(services => services.AddSingleton<ICapPublisher>(publisher));
        var catalog = BuildCatalog();

        var result = await CapTestHost.RunAsync(provider, catalog, "run-cap-consumer-orders-created", new
        {
            payload = new { orderId = 2 },
            headers = new Dictionary<string, string> { ["cap-callback-name"] = "orders.reply" },
        });

        Assert.True(result.Succeeded, result.Error);
        var run = Assert.IsType<CapConsumerRunResult>(result.Value);
        Assert.Equal("orders.created", run.Topic);
        Assert.Equal("handled", run.Result);
        Assert.Equal("orders.reply", run.CallbackName);
        Assert.Equal("order-subscriber", run.CallbackHeaders!["handled-by"]);
        Assert.StartsWith("agent-", run.MessageId, StringComparison.Ordinal);
        Assert.Empty(publisher.Published);
    }

    [Fact]
    public async Task Running_a_consumer_reports_the_group_and_prefixed_topic_CAP_would_use()
    {
        using var provider = CapTestHost.BuildProvider(capOptions: options =>
        {
            options.TopicNamePrefix = "prod";
            options.DefaultGroupName = "agents";
        });
        var catalog = BuildCatalog();

        var result = await CapTestHost.RunAsync(provider, catalog, "run-cap-consumer-orders-created", new { payload = new { orderId = 2 } });

        var run = Assert.IsType<CapConsumerRunResult>(result.Value);
        Assert.Equal("prod.orders.created", run.Topic);
        Assert.Equal("agents.v1", run.Group);
        Assert.Equal("prod.orders.created", Assert.Single(provider.GetRequiredService<RecordingSink>().Received).MessageName);
    }

    [Fact]
    public async Task The_configured_application_name_sets_the_default_group_of_listed_and_run_consumers()
    {
        using var provider = CapTestHost.BuildProvider(
            services => services.ConfigureAgentSurfaceCapApplication("Contoso.Orders"),
            capOptions: options => options.TopicNamePrefix = "prod");
        var catalog = BuildCatalog();

        var result = await CapTestHost.RunAsync(provider, catalog, "run-cap-consumer-orders-created", new { payload = new { orderId = 4 } });

        var run = Assert.IsType<CapConsumerRunResult>(result.Value);
        Assert.Equal("cap.queue.contoso.orders.v1", run.Group);
        Assert.Equal("prod.orders.created", run.Topic);
    }

    [Fact]
    public async Task An_explicit_default_group_beats_the_derived_one_and_wins_over_AddCap_order()
    {
        using var provider = CapTestHost.BuildProvider(
            services => services.ConfigureAgentSurfaceCapApplication("Contoso.Orders", "orders-workers"),
            capOptions: options => options.DefaultGroupName = "set-by-the-cli-host");
        var catalog = new OperationCatalogBuilder().AddCapConsumerRunnerOperations().Build();

        var result = await CapTestHost.RunAsync(provider, catalog, "list-cap-consumers");

        var consumers = Assert.IsAssignableFrom<IReadOnlyList<CapConsumerInfo>>(result.Value);
        Assert.Contains(consumers, consumer => consumer.Group.StartsWith("orders-workers.", StringComparison.Ordinal));
        Assert.DoesNotContain(consumers, consumer => consumer.Group.Contains("set-by-the-cli-host", StringComparison.Ordinal));
    }

    [Fact]
    public void An_empty_application_name_is_rejected()
    {
        Assert.Throws<ArgumentException>(() => new ServiceCollection().ConfigureAgentSurfaceCapApplication(" "));
    }
    [Fact]
    public async Task Running_a_consumer_without_a_payload_parameter_runs_the_handler()
    {
        using var provider = CapTestHost.BuildProvider();

        var result = await CapTestHost.RunAsync(provider, BuildCatalog(), "run-cap-consumer-maintenance-ping");

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("pong", Assert.IsType<CapConsumerRunResult>(result.Value).Result);
    }

    [Fact]
    public async Task Running_a_typed_consumer_without_a_payload_is_a_usage_error_that_names_the_input()
    {
        using var provider = CapTestHost.BuildProvider();

        var result = await CapTestHost.RunAsync(provider, BuildCatalog(), "run-cap-consumer-orders-created", new { headers = new Dictionary<string, string> { ["x-tenant"] = "a" } });

        Assert.False(result.Succeeded);
        Assert.True(result.IsUsageError);
        Assert.Contains("payload", result.Error);
        Assert.Empty(provider.GetRequiredService<RecordingSink>().Received);
    }

    [Fact]
    public async Task Running_a_consumer_runs_the_ISubscribeFilter_pipeline()
    {
        using var provider = CapTestHost.BuildProvider(services => services.AddScoped<ISubscribeFilter, RecordingFilter>());

        var result = await CapTestHost.RunAsync(provider, BuildCatalog(), "run-cap-consumer-orders-created", new { payload = new { orderId = 3 } });

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(["executing", "executed"], provider.GetRequiredService<RecordingSink>().FilterEvents);
    }

    [Fact]
    public async Task A_handler_exception_surfaces_as_an_operation_failure()
    {
        using var provider = CapTestHost.BuildProvider();
        var catalog = BuildCatalog();

        var result = await CapTestHost.CreateInvoker(provider).InvokeAsync(
            CapTestHost.Operation(catalog, "run-cap-consumer-failing-run"),
            CapTestHost.Inputs(new { payload = new { message = "x" } }),
            TestContext.Current.CancellationToken,
            OperationConfirmation.Confirmed,
            new OperationInvocationContext { Surface = AgentSurface.Cli });

        Assert.False(result.Succeeded);
        Assert.Equal("boom", result.Error);
    }

    [Fact]
    public async Task Running_a_consumer_respects_the_CAP_JSON_serializer_options()
    {
        using var provider = CapTestHost.BuildProvider(capOptions: options => options.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);

        var result = await CapTestHost.RunAsync(provider, BuildCatalog(), "run-cap-consumer-snake-order", new { payload = new { orderId = 5 } });

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(5, Assert.Single(provider.GetRequiredService<RecordingSink>().Received).OrderId);
    }

    [Fact]
    public async Task Running_a_consumer_requires_confirmation()
    {
        using var provider = CapTestHost.BuildProvider();

        var result = await CapTestHost.RunAsync(provider, BuildCatalog(), "run-cap-consumer-orders-created", new { payload = new { orderId = 1 } }, confirmed: false);

        Assert.False(result.Succeeded);
        Assert.True(result.IsConfirmationRequired);
        Assert.Empty(provider.GetRequiredService<RecordingSink>().Received);
    }

    [Fact]
    public async Task Running_a_consumer_when_CAP_is_not_registered_fails_with_a_clear_message()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();

        var result = await CapTestHost.CreateInvoker(provider).InvokeAsync(
            CapTestHost.Operation(BuildCatalog(), "run-cap-consumer-orders-created"),
            CapTestHost.Inputs(new { payload = new { orderId = 1 } }),
            TestContext.Current.CancellationToken,
            OperationConfirmation.Confirmed,
            new OperationInvocationContext { Surface = AgentSurface.Cli });

        Assert.False(result.Succeeded);
        Assert.Contains("AddCap", result.Error);
    }

    [Fact]
    public async Task ListCapConsumers_returns_the_consumers_known_to_CAP()
    {
        using var provider = CapTestHost.BuildProvider();
        var catalog = new OperationCatalogBuilder().AddCapConsumerRunnerOperations().Build();

        var result = await CapTestHost.RunAsync(provider, catalog, "list-cap-consumers", confirmed: false);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(AgentSafetyLevel.Safe, CapTestHost.Operation(catalog, "list-cap-consumers").SafetyLevel);
        var consumers = Assert.IsAssignableFrom<IReadOnlyList<CapConsumerInfo>>(result.Value);
        var order = Assert.Single(consumers, consumer => consumer.ConsumerType == typeof(OrderSubscriber).FullName);
        Assert.Equal("orders.created", order.Topic);
        Assert.Equal("OnOrderCreated", order.Method);
        Assert.Contains(consumers, consumer => consumer.Topic == "audit.#");
    }

    [Fact]
    public async Task RunCapConsumer_matches_wildcard_subscribers_by_topic()
    {
        using var provider = CapTestHost.BuildProvider();
        var catalog = new OperationCatalogBuilder().AddCapConsumerRunnerOperations().Build();

        var result = await CapTestHost.RunAsync(provider, catalog, "run-cap-consumer", new { topic = "audit.login.failed", payload = new { message = "denied" } });

        Assert.True(result.Succeeded, result.Error);
        var received = Assert.Single(provider.GetRequiredService<RecordingSink>().Received);
        Assert.Equal("denied", received.Customer);
        Assert.Equal("audit.login.failed", received.MessageName);
    }

    [Fact]
    public async Task RunCapConsumer_without_a_group_finds_a_wildcard_consumer_after_CAP_cached_the_default_group()
    {
        using var provider = CapTestHost.BuildProvider();
        var selector = provider.GetRequiredService<IConsumerServiceSelector>();
        var defaultGroup = selector.SelectCandidates().First(candidate => candidate.ImplTypeInfo == typeof(WildcardSubscriber)).Attribute.Group;
        Assert.NotNull(selector.SelectBestCandidate("audit.login", GroupCandidates(selector, defaultGroup)));
        var catalog = new OperationCatalogBuilder().AddCapConsumerRunnerOperations().Build();

        var result = await CapTestHost.RunAsync(provider, catalog, "run-cap-consumer", new { topic = "beta.one", payload = new { message = "x" } });

        Assert.True(result.Succeeded, result.Error);
        var run = Assert.IsType<CapConsumerRunResult>(result.Value);
        Assert.StartsWith("beta.", run.Group, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunCapConsumer_without_a_group_does_not_poison_the_wildcard_cache_CAP_keeps_per_group()
    {
        using var provider = CapTestHost.BuildProvider();
        var selector = provider.GetRequiredService<IConsumerServiceSelector>();
        var defaultGroup = selector.SelectCandidates().First(candidate => candidate.ImplTypeInfo == typeof(WildcardSubscriber)).Attribute.Group;
        var catalog = new OperationCatalogBuilder().AddCapConsumerRunnerOperations().Build();

        var result = await CapTestHost.RunAsync(provider, catalog, "run-cap-consumer", new { topic = "beta.one", payload = new { message = "x" } });

        Assert.True(result.Succeeded, result.Error);
        Assert.Null(selector.SelectBestCandidate("beta.one", GroupCandidates(selector, defaultGroup)));
        Assert.NotNull(selector.SelectBestCandidate("audit.login", GroupCandidates(selector, defaultGroup)));
        Assert.NotNull(selector.SelectBestCandidate("beta.one", GroupCandidates(selector, "beta.")));
    }
    [Fact]
    public async Task RunCapConsumer_without_a_group_reports_every_group_that_matches_the_topic()
    {
        using var provider = CapTestHost.BuildProvider();
        var catalog = new OperationCatalogBuilder().AddCapConsumerRunnerOperations().Build();
        var betaGroup = GroupCandidates(provider.GetRequiredService<IConsumerServiceSelector>(), "beta.")[0].Attribute.Group;

        var ambiguous = await CapTestHost.RunAsync(provider, catalog, "run-cap-consumer", new { topic = "shared.one", payload = new { message = "x" } });
        var scoped = await CapTestHost.RunAsync(provider, catalog, "run-cap-consumer", new { topic = "shared.one", group = betaGroup, payload = new { message = "x" } });

        Assert.False(ambiguous.Succeeded);
        Assert.Contains("group", ambiguous.Error);
        Assert.Contains("alpha.", ambiguous.Error);
        Assert.Contains("beta.", ambiguous.Error);
        Assert.True(scoped.Succeeded, scoped.Error);
    }

    private static List<ConsumerExecutorDescriptor> GroupCandidates(IConsumerServiceSelector selector, string group) =>
        selector.SelectCandidates()
            .Where(candidate => group.EndsWith('.') ? candidate.Attribute.Group.StartsWith(group, StringComparison.Ordinal) : candidate.Attribute.Group == group)
            .ToList();
    [Fact]
    public async Task RunCapConsumer_fails_clearly_for_an_unknown_topic()
    {
        using var provider = CapTestHost.BuildProvider();
        var catalog = new OperationCatalogBuilder().AddCapConsumerRunnerOperations().Build();

        var result = await CapTestHost.RunAsync(provider, catalog, "run-cap-consumer", new { topic = "nothing.here" });

        Assert.False(result.Succeeded);
        Assert.Contains("nothing.here", result.Error);
    }

    [Fact]
    public async Task RunCapConsumer_accepts_a_topic_with_or_without_the_CAP_topic_prefix()
    {
        using var provider = CapTestHost.BuildProvider(capOptions: options => options.TopicNamePrefix = "dev");
        var catalog = new OperationCatalogBuilder().AddCapConsumerRunnerOperations().Build();

        var bare = await CapTestHost.RunAsync(provider, catalog, "run-cap-consumer", new { topic = "orders.created", payload = new { orderId = 1 } });
        var prefixed = await CapTestHost.RunAsync(provider, catalog, "run-cap-consumer", new { topic = "dev.orders.created", payload = new { orderId = 2 } });
        var unknown = await CapTestHost.RunAsync(provider, catalog, "run-cap-consumer", new { topic = "nothing.here" });

        Assert.True(bare.Succeeded, bare.Error);
        Assert.True(prefixed.Succeeded, prefixed.Error);
        Assert.Equal("dev.orders.created", Assert.IsType<CapConsumerRunResult>(bare.Value).Topic);
        var received = provider.GetRequiredService<RecordingSink>().Received.ToArray();
        Assert.Equal([1, 2], received.Select(item => item.OrderId));
        Assert.All(received, item => Assert.Equal("dev.orders.created", item.MessageName));
        Assert.False(unknown.Succeeded);
        Assert.True(unknown.IsUsageError);
        Assert.Contains("No CAP consumer matches topic 'nothing.here'", unknown.Error);
    }

    [Fact]
    public async Task RunCapConsumer_without_a_topic_prefix_runs_with_the_topic_as_given()
    {
        using var provider = CapTestHost.BuildProvider();
        var catalog = new OperationCatalogBuilder().AddCapConsumerRunnerOperations().Build();

        var result = await CapTestHost.RunAsync(provider, catalog, "run-cap-consumer", new { topic = "orders.created", payload = new { orderId = 1 } });

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("orders.created", Assert.IsType<CapConsumerRunResult>(result.Value).Topic);
        Assert.Equal("orders.created", Assert.Single(provider.GetRequiredService<RecordingSink>().Received).MessageName);
    }

    [Fact]
    public async Task The_command_line_runs_a_consumer_and_publishes_through_the_catalog()
    {
        var publisher = new RecordingPublisher();
        using var provider = CapTestHost.BuildProvider(services => services.AddSingleton<ICapPublisher>(publisher));
        var catalog = new OperationCatalogBuilder()
            .AddCapPublishOperation()
            .AddCapConsumerOperations(TestAssembly)
            .Build();
        var adapter = new OperationCommandLineAdapter(catalog, CapTestHost.CreateInvoker(provider));

        var run = await adapter.ExecuteAsync(["CAP", "consumers", "run-cap-consumer-orders-created", "--payload", "{\"orderId\":7}", "--confirm"], TestContext.Current.CancellationToken);
        var unconfirmed = await adapter.ExecuteAsync(["CAP", "consumers", "run-cap-consumer-orders-created", "--payload", "{\"orderId\":8}"], TestContext.Current.CancellationToken);
        var publish = await adapter.ExecuteAsync(["CAP", "publish-cap-message", "--name", "orders.created", "--payload", "{\"orderId\":9}", "--confirm"], TestContext.Current.CancellationToken);

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("agent-", run.Output);
        Assert.Equal(1, unconfirmed.ExitCode);
        Assert.Equal(0, publish.ExitCode);
        Assert.Equal(7, Assert.Single(provider.GetRequiredService<RecordingSink>().Received).OrderId);
        Assert.Equal("orders.created", Assert.Single(publisher.Published).Name);
    }
}

