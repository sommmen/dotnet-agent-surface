using System.Collections.Concurrent;
using DotNetCore.CAP;
using DotNetCore.CAP.Filter;
using DotNetCore.CAP.Internal;
using DotNetCore.CAP.Messages;
using DotNetCore.CAP.Transport;

namespace DotNetAgentSurface.Cap.Tests.Unit;

public sealed class OrderCreated
{
    public int OrderId { get; set; }

    public string? Customer { get; set; }
}

public sealed class InvoicePaid
{
    public string InvoiceNumber { get; set; } = string.Empty;
}

public sealed class AuditMessage
{
    public string Message { get; set; } = string.Empty;
}

public sealed class SnakeOrder
{
    public int OrderId { get; set; }
}

public sealed record Received(
    int OrderId,
    string? Customer,
    Guid ScopeId,
    string? Tenant,
    string? MessageName,
    CancellationToken Token);

public sealed class RecordingSink
{
    public ConcurrentQueue<Received> Received { get; } = new();

    public ConcurrentQueue<string> FilterEvents { get; } = new();
}

public sealed class ScopeMarker
{
    public Guid Id { get; } = Guid.NewGuid();
}

public sealed class OrderSubscriber(RecordingSink sink, ScopeMarker marker) : ICapSubscribe
{
    [CapSubscribe("orders.created")]
    public string OnOrderCreated(OrderCreated order, [FromCap] CapHeader header, CancellationToken cancellationToken)
    {
        sink.Received.Enqueue(new Received(
            order.OrderId,
            order.Customer,
            marker.Id,
            header.TryGetValue("x-tenant", out var tenant) ? tenant : null,
            header.TryGetValue(DotNetCore.CAP.Messages.Headers.MessageName, out var name) ? name : null,
            cancellationToken));
        header.AddResponseHeader("handled-by", "order-subscriber");
        return "handled";
    }
}

public sealed class ShadowOrderSubscriber : ICapSubscribe
{
    [CapSubscribe("orders.created")]
    public void OnOrderCreated(OrderCreated order)
    {
    }
}

[CapSubscribe("billing")]
public sealed class BillingSubscriber : ICapSubscribe
{
    [CapSubscribe("invoice.paid", isPartial: true)]
    public Task OnInvoicePaid(InvoicePaid invoice) => Task.CompletedTask;
}

public sealed class MultiTopicSubscriber : ICapSubscribe
{
    [CapSubscribe("multi.one")]
    [CapSubscribe("multi.two")]
    public void OnMessage(AuditMessage message)
    {
    }
}

public sealed class WildcardSubscriber(RecordingSink sink) : ICapSubscribe
{
    [CapSubscribe("audit.#")]
    public void OnAudit(AuditMessage message, [FromCap] CapHeader header)
    {
        sink.Received.Enqueue(new Received(0, message.Message, Guid.Empty, null, header[DotNetCore.CAP.Messages.Headers.MessageName], default));
    }
}

public sealed class AlphaWildcardSubscriber : ICapSubscribe
{
    [CapSubscribe("alpha.#", Group = "alpha")]
    public void OnAlpha(AuditMessage message)
    {
    }
}

public sealed class BetaWildcardSubscriber : ICapSubscribe
{
    [CapSubscribe("beta.#", Group = "beta")]
    public void OnBeta(AuditMessage message)
    {
    }
}

public sealed class AlphaSharedSubscriber : ICapSubscribe
{
    [CapSubscribe("shared.#", Group = "alpha")]
    public void OnShared(AuditMessage message)
    {
    }
}

public sealed class BetaSharedSubscriber : ICapSubscribe
{
    [CapSubscribe("shared.#", Group = "beta")]
    public void OnShared(AuditMessage message)
    {
    }
}

public sealed class AmbiguousSubscriber : ICapSubscribe
{
    [CapSubscribe("bad.two")]
    public void OnMessage(OrderCreated first, InvoicePaid second)
    {
    }
}

public sealed class NoPayloadSubscriber : ICapSubscribe
{
    [CapSubscribe("maintenance.ping")]
    public Task<string> Ping(CancellationToken cancellationToken) => Task.FromResult("pong");
}

public sealed class FailingSubscriber : ICapSubscribe
{
    [CapSubscribe("failing.run")]
    public void Run(AuditMessage message) => throw new InvalidOperationException("boom");
}

public sealed class SnakeSubscriber(RecordingSink sink) : ICapSubscribe
{
    [CapSubscribe("snake.order")]
    public void OnOrder(SnakeOrder order)
    {
        sink.Received.Enqueue(new Received(order.OrderId, null, Guid.Empty, null, null, default));
    }
}

public sealed class LegacyOrdersController
{
    [CapSubscribe("legacy.orders")]
    public void OnOrder(OrderCreated order)
    {
    }
}

public sealed class RecordingTransport : ITransport
{
    public ConcurrentQueue<TransportMessage> Sent { get; } = new();

    public BrokerAddress BrokerAddress { get; } = new("recording", "localhost");

    public Task<OperateResult> SendAsync(TransportMessage message)
    {
        Sent.Enqueue(message);
        return Task.FromResult(OperateResult.Success);
    }
}

public sealed class FailingTransport : ITransport
{
    public BrokerAddress BrokerAddress { get; } = new("failing", "localhost");

    public Task<OperateResult> SendAsync(TransportMessage message) =>
        Task.FromResult(OperateResult.Failed(new InvalidOperationException("ACCESS_REFUSED - Login was refused\nsecond line")));
}

public sealed class HangingTransport : ITransport
{
    private readonly TaskCompletionSource<OperateResult> _never = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public BrokerAddress BrokerAddress { get; } = new("hanging", "localhost");

    public Task<OperateResult> SendAsync(TransportMessage message) => _never.Task;
}

public sealed class SpyConsumerRegister : IConsumerRegister
{
    public int StartCount { get; private set; }

    public bool IsHealthy() => false;

    public ValueTask ReStartAsync(bool force = false) => ValueTask.CompletedTask;

    public ValueTask StartAsync(CancellationToken stoppingToken)
    {
        StartCount++;
        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
    }
}

public sealed class UncommittedTransaction : CapTransactionBase
{
    public UncommittedTransaction(IDispatcher dispatcher)
        : base(dispatcher)
    {
        DbTransaction = new object();
    }

    public override void Commit() => Flush();

    public override Task CommitAsync(CancellationToken cancellationToken = default) => FlushAsync();

    public override void Rollback()
    {
    }

    public override Task RollbackAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}

public sealed class RecordingFilter(RecordingSink sink) : SubscribeFilter
{
    public override Task OnSubscribeExecutingAsync(ExecutingContext context)
    {
        sink.FilterEvents.Enqueue("executing");
        return Task.CompletedTask;
    }

    public override Task OnSubscribeExecutedAsync(ExecutedContext context)
    {
        sink.FilterEvents.Enqueue("executed");
        return Task.CompletedTask;
    }
}