using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using RetailFlow.Application.Events;
using RetailFlow.Application.Orders;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Messaging;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Worker;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class OrderAnalyticsProjectionTests
{
    [Theory]
    [Trait("Category", "RabbitMQ")]
    [InlineData(false)]
    [InlineData(true)]
    public Task ApprovedDeadLetterReplayAppliesMissingEffectAndDeduplicatesCommittedEffect(bool previouslyCommitted) =>
        RunDeadLetterRecoveryAsync(async (db, options, broker, channel, confirmed, marker, recovery, ct) =>
        {
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TABLE retailflow.replay_probe (event_id uuid NOT NULL);
                CREATE FUNCTION retailflow.record_projection_insert() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    INSERT INTO retailflow.replay_probe VALUES (NEW.last_event_id);
                    RETURN NEW;
                END;
                $$;
                CREATE TRIGGER observe_projection_insert BEFORE INSERT ON retailflow.order_analytics
                    FOR EACH ROW EXECUTE FUNCTION retailflow.record_projection_insert();
                """, ct);
            DateTime? originalReceipt = null;
            if (previouslyCommitted)
            {
                await DeliverAsync(new OrderAnalyticsEventHandler(new PostgresProcessedMessages(options)), confirmed, ct);
                originalReceipt = await ReadReceiptTimeAsync();
            }

            var inventoryBefore = await db.Inventory.OrderBy(row => row.StoreId).ThenBy(row => row.ProductId)
                .Select(row => new { row.StoreId, row.ProductId, row.OnHand, row.Reserved }).ToArrayAsync(ct);
            var movementsBefore = await db.InventoryMovements.CountAsync(ct);
            await DeadLetterAsync(channel, confirmed, ct);
            var plan = await recovery.InspectAsync(EventRecoveryTarget.Analytics, confirmed.EventId, ct);
            await recovery.ApplyAsync(plan.Target, plan.EventId, Approve(plan), ct);
            await WaitForReadyAsync(channel, RabbitMqTopology.OrderAnalyticsDeadLetterQueue, 0, ct);
            Assert.Null(await channel.BasicGetAsync(RabbitMqTopology.AuditQueue, autoAck: false, ct));

            // Keep the replay queued until a real consumer starts. The following marker establishes settlement order.
            await PublishAsync(channel, RabbitMqTopology.AnalyticsReplayExchange, marker, ct);
            using var host = CreateRecoveryConsumer(db, broker);
            await host.StartAsync(ct);
            try
            {
                while (!await db.ProcessedMessages.AnyAsync(row => row.EventId == marker.EventId &&
                    row.ConsumerName == OrderAnalyticsEventHandler.ConsumerName, ct))
                {
                    await Task.Delay(50, ct);
                }
            }
            finally
            {
                await host.StopAsync(CancellationToken.None);
            }

            var analytics = await db.OrderAnalytics.SingleAsync(row => row.OrderId == confirmed.AggregateId, ct);
            Assert.Equal(24.68m, analytics.CompletedSalesAmount);
            Assert.Equal(confirmed.EventId, analytics.LastEventId);
            Assert.Equal(1, await db.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value" FROM retailflow.replay_probe WHERE event_id = {confirmed.EventId}
                """).SingleAsync(ct));
            var receiptTime = await ReadReceiptTimeAsync();
            if (originalReceipt.HasValue)
            {
                Assert.Equal(originalReceipt, receiptTime);
            }

            Assert.Equal(inventoryBefore, await db.Inventory.OrderBy(row => row.StoreId).ThenBy(row => row.ProductId)
                .Select(row => new { row.StoreId, row.ProductId, row.OnHand, row.Reserved }).ToArrayAsync(ct));
            Assert.Equal(movementsBefore, await db.InventoryMovements.CountAsync(ct));
            Assert.Equal(0u, (await channel.QueueDeclarePassiveAsync(RabbitMqTopology.OrderAnalyticsDeadLetterQueue, ct)).MessageCount);
            var unsettled = await channel.BasicGetAsync(RabbitMqTopology.OrderAnalyticsQueue, autoAck: true, ct);
            if (unsettled is not null)
            {
                Assert.Equal(marker.EventId.ToString("D"), unsettled.BasicProperties.MessageId);
            }

            Task<DateTime> ReadReceiptTimeAsync() => db.ProcessedMessages.Where(row => row.EventId == confirmed.EventId &&
                row.ConsumerName == OrderAnalyticsEventHandler.ConsumerName).Select(row => row.ProcessedAtUtc).SingleAsync(ct);
        });

    [Fact]
    [Trait("Category", "RabbitMQ")]
    public Task MismatchedApprovalOrPayloadLeavesDeadLetterAndDoesNotPublish() =>
        RunDeadLetterRecoveryAsync(async (db, _, _, channel, confirmed, _, recovery, ct) =>
        {
            var modified = confirmed with { Payload = JsonSerializer.SerializeToElement(new { orderId = confirmed.AggregateId }) };
            await DeadLetterAsync(channel, modified, ct);
            var plan = await recovery.InspectAsync(EventRecoveryTarget.Analytics, confirmed.EventId, ct);
            var approval = Approve(plan);
            await AssertRecoveryFailureAsync("invalid_approval", () => recovery.ApplyAsync(plan.Target, plan.EventId,
                approval with { Approver = approval.Operator.ToUpperInvariant() }, ct));
            await AssertRecoveryFailureAsync("approval_fingerprint_mismatch", () => recovery.ApplyAsync(plan.Target, plan.EventId,
                approval with { Fingerprint = new string('0', 64) }, ct));
            await AssertRecoveryFailureAsync("dead_letter_does_not_match_approval", () => recovery.ApplyAsync(plan.Target, plan.EventId, approval, ct));

            await WaitForReadyAsync(channel, RabbitMqTopology.OrderAnalyticsDeadLetterQueue, 1, ct);
            var retained = Assert.IsType<BasicGetResult>(await channel.BasicGetAsync(RabbitMqTopology.OrderAnalyticsDeadLetterQueue, autoAck: true, ct));
            Assert.Equal(confirmed.EventId.ToString("D"), retained.BasicProperties.MessageId);
            Assert.Null(await channel.BasicGetAsync(RabbitMqTopology.OrderAnalyticsQueue, autoAck: false, ct));
            Assert.Empty(await db.ProcessedMessages.ToListAsync(ct));
        });

    [Fact]
    [Trait("Category", "RabbitMQ")]
    public Task UnroutableReplayLeavesOriginalAvailable() =>
        RunDeadLetterRecoveryAsync(async (_, _, _, channel, confirmed, _, recovery, ct) =>
        {
            await DeadLetterAsync(channel, confirmed, ct);
            var plan = await recovery.InspectAsync(EventRecoveryTarget.Analytics, confirmed.EventId, ct);
            await channel.QueueUnbindAsync(RabbitMqTopology.OrderAnalyticsQueue, RabbitMqTopology.AnalyticsReplayExchange,
                confirmed.EventType, cancellationToken: ct);
            try
            {
                var failure = await Assert.ThrowsAnyAsync<PublishException>(() => recovery.ApplyAsync(plan.Target, plan.EventId, Approve(plan), ct));
                Assert.True(failure.IsReturn);
                await WaitForReadyAsync(channel, RabbitMqTopology.OrderAnalyticsDeadLetterQueue, 1, ct);
                var retained = Assert.IsType<BasicGetResult>(await channel.BasicGetAsync(RabbitMqTopology.OrderAnalyticsDeadLetterQueue, autoAck: true, ct));
                Assert.Equal(confirmed.EventId.ToString("D"), retained.BasicProperties.MessageId);
                Assert.Null(await channel.BasicGetAsync(RabbitMqTopology.AuditQueue, autoAck: false, ct));
            }
            finally
            {
                await channel.QueueBindAsync(RabbitMqTopology.OrderAnalyticsQueue, RabbitMqTopology.AnalyticsReplayExchange,
                    confirmed.EventType, cancellationToken: ct);
            }
        });

    [Fact]
    public Task QuarantineApprovalCanReleaseOnlyTheInspectedOutboxState() =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var order = (await SeedOrdersAsync(db, options, ct)).Confirmed;
            var message = await ReadEventAsync(db, order, OrderConfirmed.EventType, ct);
            var recovery = new EventRecovery(db, Options.Create(new MessagingOptions()), NullLogger<EventRecovery>.Instance);
            await QuarantineAsync();
            var before = await recovery.InspectAsync(EventRecoveryTarget.Outbox, message.EventId, ct);
            await QuarantineAsync();
            await AssertRecoveryFailureAsync("approval_fingerprint_mismatch", () => recovery.ApplyAsync(before.Target, before.EventId, Approve(before), ct));
            var plan = await recovery.InspectAsync(before.Target, before.EventId, ct);
            await recovery.ApplyAsync(plan.Target, plan.EventId, Approve(plan), ct);
            await AssertRecoveryFailureAsync("outbox_state_ineligible", () => recovery.ApplyAsync(plan.Target, plan.EventId, Approve(plan), ct));

            var row = await db.OutboxEvents.AsNoTracking().SingleAsync(item => item.EventId == message.EventId, ct);
            Assert.Equal(0, row.AttemptCount);
            Assert.Null(row.ClaimToken);
            Assert.Null(row.QuarantinedAtUtc);
            Assert.Null(row.PublishedAtUtc);
            Assert.Null(row.LastErrorCode);
            var original = await ReadEventAsync(db, order, OrderConfirmed.EventType, ct);
            Assert.Equal(message.EventId, original.EventId);
            Assert.True(JsonElement.DeepEquals(message.Payload, original.Payload));
            Assert.Contains(await new PostgresOutboxDispatch(db).ClaimAsync(Guid.NewGuid(), 50, 10, TimeSpan.FromMinutes(1), ct),
                claimed => claimed.EventId == message.EventId && claimed.AttemptCount == 1);

            Task<int> QuarantineAsync() => db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE retailflow.outbox_events SET attempt_count = 10, last_error_code = 'broker_unavailable',
                    quarantined_at = greatest(statement_timestamp(), quarantined_at + interval '1 microsecond')
                WHERE event_id = {message.EventId}
                """, ct);
        });

    private async Task RunDeadLetterRecoveryAsync(Func<RetailFlowDbContext, DbContextOptions<RetailFlowDbContext>, Uri, IChannel,
        IntegrationEventEnvelope, IntegrationEventEnvelope, EventRecovery, CancellationToken, Task> run)
    {
        await using var broker = new RabbitMqTestBroker();
        await broker.StartAsync();
        await database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var seeded = await SeedOrdersAsync(db, options, ct);
            var confirmed = await ReadEventAsync(db, seeded.Confirmed, OrderConfirmed.EventType, ct);
            var marker = await ReadEventAsync(db, seeded.Reserved, OrderReserved.EventType, ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE retailflow.outbox_events SET attempt_count = 1, published_at = statement_timestamp() WHERE event_id = {confirmed.EventId}
                """, ct);
            var factory = new ConnectionFactory { Uri = broker.ConnectionUri, AutomaticRecoveryEnabled = false };
            await using var connection = await factory.CreateConnectionAsync(ct);
            await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(true, true), ct);
            await RabbitMqTopology.DeclareAsync(channel, ct);
            var recovery = new EventRecovery(db, Options.Create(new MessagingOptions { ConnectionUri = broker.ConnectionUri.AbsoluteUri }),
                NullLogger<EventRecovery>.Instance);
            await run(db, options, broker.ConnectionUri, channel, confirmed, marker, recovery, ct);
        });
    }

    private static async Task DeadLetterAsync(IChannel channel, IntegrationEventEnvelope message, CancellationToken ct)
    {
        await PublishAsync(channel, RabbitMqTopology.EventsExchange, message, ct);
        var audit = Assert.IsType<BasicGetResult>(await channel.BasicGetAsync(RabbitMqTopology.AuditQueue, autoAck: true, ct));
        Assert.Equal(message.EventId.ToString("D"), audit.BasicProperties.MessageId);
        var target = Assert.IsType<BasicGetResult>(await channel.BasicGetAsync(RabbitMqTopology.OrderAnalyticsQueue, autoAck: false, ct));
        Assert.Equal(message.EventId.ToString("D"), target.BasicProperties.MessageId);
        await channel.BasicRejectAsync(target.DeliveryTag, requeue: false, ct);
        await WaitForReadyAsync(channel, RabbitMqTopology.OrderAnalyticsDeadLetterQueue, 1, ct);
    }

    private static ValueTask PublishAsync(IChannel channel, string exchange, IntegrationEventEnvelope message, CancellationToken ct) =>
        channel.BasicPublishAsync(exchange, message.EventType, mandatory: true,
            new BasicProperties
            {
                MessageId = message.EventId.ToString("D"),
                CorrelationId = message.CorrelationId.ToString("D"),
                Type = message.EventType,
                ContentType = "application/json",
                Persistent = true
            }, JsonSerializer.SerializeToUtf8Bytes(message, IntegrationEventJsonContext.Default.IntegrationEventEnvelope), ct);

    private static async Task WaitForReadyAsync(IChannel channel, string queue, uint count, CancellationToken ct)
    {
        while ((await channel.QueueDeclarePassiveAsync(queue, ct)).MessageCount != count)
        {
            await Task.Delay(50, ct);
        }
    }

    private static EventRecoveryApproval Approve(EventRecoveryPlan plan) => new(plan.Fingerprint, "CHG-1042", "replay-operator", "independent-reviewer");

    private static async Task AssertRecoveryFailureAsync(string error, Func<Task> action) =>
        Assert.Equal(error, (await Assert.ThrowsAsync<EventRecoveryException>(action)).Message);

    private static IHost CreateRecoveryConsumer(RetailFlowDbContext db, Uri broker)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = db.Database.GetConnectionString(),
            ["Messaging:ConnectionUri"] = broker.AbsoluteUri,
            ["Messaging:ConsumerPrefetch"] = "1"
        });
        builder.Services.AddRetailFlowWorkerOptions(builder.Configuration);
        builder.Services.AddRetailFlowPersistence();
        MessagingMetrics.AddTo(builder.Services);
        builder.Services.AddScoped<OrderAnalyticsEventHandler>();
        builder.Services.AddHostedService<RabbitMqOrderAnalyticsConsumer>();
        return builder.Build();
    }
}
