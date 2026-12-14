using DotNetAgentSurface.Cap;
using DotNetAgentSurface.Core;
using DotNetAgentSurface.Hosting;
using DotNetCore.CAP;
using DotNetCore.CAP.Messages;
using DotNetCore.CAP.Transport;
using Microsoft.Extensions.DependencyInjection;
using Savorboard.CAP.InMemoryMessageQueue;

namespace DotNetAgentSurface.Samples.Commands;

internal static class CapCommand
{
    public static Task<int> RunAsync(string[] args)
    {
        var catalog = new OperationCatalogBuilder()
            .AddCapPublishOperation()
            .AddCapConsumerOperations([typeof(CapCommand).Assembly])
            .AddCapConsumerRunnerOperations()
            .Build();

        return AgentSurfaceCliHost.RunAsync(args, catalog, BuildServices, options =>
        {
            options.ExecutableName = "das-samples cap";
            options.SkillName = "cap";
            options.SkillDescription = "Publish CAP messages and run CAP consumers in-process through the CLI.";
            options.ResolveFiltersFromServices = true;
        });
    }

    private static IServiceProvider BuildServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTransient<ICapSubscribe, OrderSubscriber>();
        services.AddCap(options =>
        {
            options.UseInMemoryStorage();
            options.UseInMemoryMessageQueue();
            options.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
        });
        // The in-memory queue only delivers to a running consumer register, which a one-shot CLI never starts, so the send goes to a transport that accepts it.
        services.AddSingleton<ITransport, LoopbackTransport>();
        services.AddAgentSurfaceCapPublisher();
        return services.BuildServiceProvider();
    }
}

internal sealed record OrderCreated(int OrderId, string? Customer);

internal sealed class OrderSubscriber : ICapSubscribe
{
    /// <summary>Handles a newly created order.</summary>
    /// <param name="order">The order payload.</param>
    [CapSubscribe("orders.created")]
    public string OnOrderCreated(OrderCreated order) => $"Handled order {order.OrderId} for {order.Customer ?? "an unknown customer"}.";
}

internal sealed class LoopbackTransport : ITransport
{
    public BrokerAddress BrokerAddress { get; } = new("loopback", "localhost");

    public Task<OperateResult> SendAsync(TransportMessage message) => Task.FromResult(OperateResult.Success);
}
