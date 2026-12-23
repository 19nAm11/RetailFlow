using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using RabbitMQ.Client;
using RetailFlow.Application.Events;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Orders;
using RetailFlow.Infrastructure.Messaging;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Worker;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class OrderAnalyticsProjectionTests
{
    [Fact]
    [Trait("Category", "RabbitMQ")]
    public async Task BothConsumersRedeliverCommittedSaleAndDeadLetterUnsupportedVersionWithoutAnotherWrite()
    {
        await using var broker = new RabbitMqTestBroker();
        await broker.StartAsync();
        await database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var orders = await SeedOrdersAsync(db, options, ct);
            var sale = await ReadEventAsync(db, orders.Confirmed, OrderConfirmed.EventType, ct);
            var reservation = await ReadEventAsync(db, orders.Reserved, OrderReserved.EventType, ct);
            var unsupported = reservation with { SchemaVersion = 2 };
            var factory = new ConnectionFactory { Uri = broker.ConnectionUri, AutomaticRecoveryEnabled = false };
            await using var connection = await factory.CreateConnectionAsync(ct);
            await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(true, true), ct);
            await RabbitMqTopology.DeclareAsync(channel, ct);

            // Stop both real subscriptions between the PostgreSQL commits and the AMQP acknowledgements.
            var pause = new PauseConsumerCommits();
            using var first = CreateOrderConsumers(db, broker.ConnectionUri, pause);
            await first.StartAsync(ct);
            try
            {
                await PublishAsync(channel, RabbitMqTopology.EventsExchange, sale, ct);
                await pause.BothCommitted.WaitAsync(TimeSpan.FromSeconds(20), ct);
                await AssertSingleSaleAsync(db, sale, ct);
            }
            finally
            {
                await first.StopAsync(CancellationToken.None);
            }

            var original = await ReadConsumerWritesAsync(db, ct);
            string[] queues = [RabbitMqTopology.AuditQueue, RabbitMqTopology.OrderAnalyticsQueue];
            foreach (var queue in queues)
            {
                await WaitForReadyAsync(channel, queue, 1, ct);
                var returned = Assert.IsType<BasicGetResult>(await channel.BasicGetAsync(queue, autoAck: false, ct));
                Assert.True(returned.Redelivered);
                Assert.Equal(sale.EventId.ToString("D"), returned.BasicProperties.MessageId);
                Assert.Equal(ToDelivery(sale).Body.ToArray(), returned.Body.ToArray());
                await channel.BasicNackAsync(returned.DeliveryTag, multiple: false, requeue: true, ct);
                await WaitForReadyAsync(channel, queue, 1, ct);
            }

            // An independent duplicate, followed by a poison message on the same publisher channel.
            await PublishAsync(channel, RabbitMqTopology.EventsExchange, sale, ct);
            await PublishAsync(channel, RabbitMqTopology.EventsExchange, unsupported, ct);
            foreach (var queue in queues)
            {
                await WaitForReadyAsync(channel, queue, 3, ct);
            }

            using var restarted = CreateOrderConsumers(db, broker.ConnectionUri);
            await restarted.StartAsync(ct);
            try
            {
                // With one prefetch credit per subscription the last delivery requires both earlier settlements.
                await AssertRejectedVersionAsync(channel, RabbitMqTopology.AuditDeadLetterQueue, unsupported, ct);
                await AssertRejectedVersionAsync(channel, RabbitMqTopology.OrderAnalyticsDeadLetterQueue, unsupported, ct);
            }
            finally
            {
                await restarted.StopAsync(CancellationToken.None);
            }

            foreach (var queue in queues)
            {
                var state = await channel.QueueDeclarePassiveAsync(queue, ct);
                Assert.Equal((0u, 0u), (state.ConsumerCount, state.MessageCount));
            }

            await AssertSingleSaleAsync(db, sale, ct);
            Assert.Equal(original, await ReadConsumerWritesAsync(db, ct));
        });
    }

    private static async Task AssertRejectedVersionAsync(IChannel channel, string queue, IntegrationEventEnvelope message,
        CancellationToken ct)
    {
        await WaitForReadyAsync(channel, queue, 1, ct);
        var rejected = Assert.IsType<BasicGetResult>(await channel.BasicGetAsync(queue, autoAck: false, ct));
        Assert.Equal((RabbitMqTopology.DeadLetterExchange, queue), (rejected.Exchange, rejected.RoutingKey));
        Assert.Equal(message.EventId.ToString("D"), rejected.BasicProperties.MessageId);
        Assert.Equal(message.CorrelationId.ToString("D"), rejected.BasicProperties.CorrelationId);
        Assert.Equal(ToDelivery(message).Body.ToArray(), rejected.Body.ToArray());
        Assert.True(rejected.BasicProperties.Headers?.ContainsKey("x-death"));
        await channel.BasicAckAsync(rejected.DeliveryTag, multiple: false, ct);
        Assert.Null(await channel.BasicGetAsync(queue, autoAck: false, ct));
    }

    private static async Task AssertSingleSaleAsync(RetailFlowDbContext db, IntegrationEventEnvelope sale, CancellationToken ct)
    {
        var receipts = await db.ProcessedMessages.AsNoTracking().OrderBy(row => row.ConsumerName).ToArrayAsync(ct);
        Assert.Equal(new[] { OrderAnalyticsEventHandler.ConsumerName, ProcessedAuditEventHandler.ConsumerName },
            receipts.Select(row => row.ConsumerName));
        Assert.All(receipts, row => Assert.Equal((sale.EventId, sale.EventType, sale.SchemaVersion, "processed"),
            (row.EventId, row.EventType, row.SchemaVersion, row.ResultCode)));
        var projection = await db.OrderAnalytics.AsNoTracking().SingleAsync(ct);
        var amount = await db.Orders.Where(row => row.Id == sale.AggregateId).Select(row => row.TotalAmount).SingleAsync(ct);
        Assert.Equal(24.68m, amount);
        Assert.Equal((sale.AggregateId, sale.EventId, OrderStatus.Confirmed, amount),
            (projection.OrderId, projection.LastEventId, projection.Status, projection.CompletedSalesAmount));
    }

    // Compare the inserting transaction IDs as well as the values to catch a rewrite with identical amounts.
    private static Task<string[]> ReadConsumerWritesAsync(RetailFlowDbContext db, CancellationToken ct) =>
        db.Database.SqlQueryRaw<string>("""
            SELECT consumer_name || '/' || xmin::text AS "Value" FROM retailflow.processed_messages
            UNION ALL
            SELECT order_id::text || '/' || xmin::text FROM retailflow.order_analytics
            ORDER BY 1
            """).ToArrayAsync(ct);

    private sealed class PauseConsumerCommits : DbTransactionInterceptor
    {
        private readonly TaskCompletionSource committed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int count;
        public Task BothCommitted => committed.Task;

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref count) == 2)
            {
                committed.TrySetResult();
            }

            return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }
}
