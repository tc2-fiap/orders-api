using FiapGames.Contracts;
using FiapGames.Orders.Api.Application.Abstractions;
using FiapGames.Orders.Api.Domain;
using FiapGames.Orders.Api.Infrastructure.Messaging;
using FiapGames.Orders.Api.Infrastructure.Persistence;
using FiapGames.Orders.Tests.Fixtures;
using MassTransit;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace FiapGames.Orders.Tests;

[Collection(PostgresCollection.Name)]
[Trait("Category", "Integration")]
public class PaymentProcessedConsumerTests(PostgresFixture postgres)
{
    private readonly IBusinessMetrics _metrics = Substitute.For<IBusinessMetrics>();

    private async Task<Guid> PendingOrder(decimal price)
    {
        var order = new Order(Guid.NewGuid(), [(Guid.NewGuid(), price)]);
        await using var db = postgres.NewContext();
        db.Orders.Add(order);
        await db.SaveChangesAsync();
        return order.Id;
    }

    private async Task Consume(Guid orderId, PaymentStatus status)
    {
        await using var db = postgres.NewContext();
        var consumer = new PaymentProcessedConsumer(db, Substitute.For<IPublishEndpoint>(), Substitute.For<IOrderStatusBroadcaster>(), _metrics, NullLogger<PaymentProcessedConsumer>.Instance);
        var context = Substitute.For<ConsumeContext<PaymentProcessedEvent>>();
        context.Message.Returns(new PaymentProcessedEvent(orderId, Guid.NewGuid(), status));
        context.CancellationToken.Returns(CancellationToken.None);
        await consumer.Consume(context);
    }

    [SkippableFact]
    public async Task An_approved_payment_counts_a_paid_order_and_its_revenue()
    {
        postgres.SkipIfUnavailable();
        var id = await PendingOrder(42.5m);

        await Consume(id, PaymentStatus.Approved);

        _metrics.Received(1).OrderSettled(OrderSettlement.Paid);
        _metrics.Received(1).OrderRevenue(42.5m);
        _metrics.DidNotReceive().OrderSettled(OrderSettlement.Failed);
    }

    [SkippableFact]
    public async Task A_rejected_payment_counts_a_failed_order_and_no_revenue()
    {
        postgres.SkipIfUnavailable();
        var id = await PendingOrder(42.5m);

        await Consume(id, PaymentStatus.Rejected);

        _metrics.Received(1).OrderSettled(OrderSettlement.Failed);
        _metrics.DidNotReceive().OrderSettled(OrderSettlement.Paid);
        _metrics.DidNotReceive().OrderRevenue(Arg.Any<decimal>());
    }

    [SkippableFact]
    public async Task A_duplicate_or_late_event_does_not_count_again()
    {
        postgres.SkipIfUnavailable();
        var id = await PendingOrder(10m);
        await Consume(id, PaymentStatus.Approved);
        _metrics.ClearReceivedCalls();

        await Consume(id, PaymentStatus.Approved);
        await Consume(id, PaymentStatus.Rejected);

        _metrics.DidNotReceiveWithAnyArgs().OrderSettled(default);
        _metrics.DidNotReceiveWithAnyArgs().OrderRevenue(default);
    }

    [SkippableFact]
    public async Task An_unknown_order_counts_nothing()
    {
        postgres.SkipIfUnavailable();

        await Consume(Guid.NewGuid(), PaymentStatus.Approved);

        _metrics.DidNotReceiveWithAnyArgs().OrderSettled(default);
    }
}
