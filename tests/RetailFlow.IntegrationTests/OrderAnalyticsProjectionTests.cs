using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RetailFlow.Application.Events;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Messaging;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Infrastructure.Persistence.Entities;
using RetailFlow.Worker;
using Xunit;

namespace RetailFlow.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
public sealed partial class OrderAnalyticsProjectionTests(PostgreSqlTestDatabase database)
{
    private static readonly DateTime FirstCreatedAt = new(2026, 1, 2, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public Task ReservationCountsNoSaleAndDuplicateConfirmationAddsOnlyOneSale() =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var seeded = await SeedOrdersAsync(db, options, ct);
            var reserved = await ReadEventAsync(db, seeded.Confirmed, OrderReserved.EventType, ct);
            var confirmed = await ReadEventAsync(db, seeded.Confirmed, OrderConfirmed.EventType, ct);
            var handler = new OrderAnalyticsEventHandler(new PostgresProcessedMessages(options));

            await DeliverAsync(handler, reserved, ct);
            var before = await db.OrderAnalytics.AsNoTracking().SingleAsync(ct);
            Assert.Equal(OrderStatus.Reserved, before.Status);
            Assert.Equal(0m, before.CompletedSalesAmount);

            await DeliverAsync(handler, confirmed, ct);
            await DeliverAsync(handler, confirmed, ct);
            await DeliverAsync(handler, reserved, ct);
            var after = await db.OrderAnalytics.AsNoTracking().SingleAsync(ct);
            Assert.Equal(OrderStatus.Confirmed, after.Status);
            Assert.Equal(24.68m, after.CompletedSalesAmount);
            Assert.Equal(confirmed.OccurredAt, after.StateChangedAtUtc);
            Assert.Equal(confirmed.EventId, after.LastEventId);
            Assert.Equal(2, await db.ProcessedMessages.CountAsync(row => row.ConsumerName == OrderAnalyticsEventHandler.ConsumerName, ct));
        });

    [Fact]
    public Task ReservationTimestampMustMatchAuthoritativeOrderCreation() =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var orderId = (await SeedOrdersAsync(db, options, ct)).Reserved;
            var original = await ReadEventAsync(db, orderId, OrderReserved.EventType, ct);

            // Simulate a retained envelope with a different timestamp from its authoritative order.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                ALTER TABLE retailflow.outbox_events DISABLE TRIGGER tr_outbox_events_preserve_envelope;
                UPDATE retailflow.outbox_events
                SET occurred_at = occurred_at + interval '1 second', dispatch_after_at = dispatch_after_at + interval '1 second'
                WHERE event_id = {original.EventId};
                ALTER TABLE retailflow.outbox_events ENABLE TRIGGER tr_outbox_events_preserve_envelope;
                """, ct);
            var mismatched = await ReadEventAsync(db, orderId, OrderReserved.EventType, ct);
            var handler = new OrderAnalyticsEventHandler(new PostgresProcessedMessages(options));

            Assert.Equal(AuditDeliveryOutcome.Reject, await handler.HandleAsync(ToDelivery(mismatched), ct));
            Assert.False(await db.OrderAnalytics.AnyAsync(row => row.OrderId == orderId, ct));
            Assert.False(await db.ProcessedMessages.AnyAsync(row => row.EventId == original.EventId, ct));
        });

    [Fact]
    public Task TerminalEventsCanArriveFirstAndTheCompletedProjectionMatchesAuthoritativeOrders() =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var seeded = await SeedOrdersAsync(db, options, ct);
            var handler = new OrderAnalyticsEventHandler(new PostgresProcessedMessages(options));
            var terminal = new[]
            {
                await ReadEventAsync(db, seeded.Confirmed, OrderConfirmed.EventType, ct),
                await ReadEventAsync(db, seeded.Cancelled, OrderCancelled.EventType, ct),
                await ReadEventAsync(db, seeded.Expired, OrderExpired.EventType, ct)
            };
            foreach (var message in terminal)
            {
                await DeliverAsync(handler, message, ct);
            }

            var orderIds = new[] { seeded.Reserved, seeded.Confirmed, seeded.Cancelled, seeded.Expired };
            var reservations = await Task.WhenAll(orderIds.Select(async orderId =>
            {
                await using var reader = new RetailFlowDbContext(options);
                return await ReadEventAsync(reader, orderId, OrderReserved.EventType, ct);
            }));
            await Task.WhenAll(reservations.Select(message => DeliverAsync(handler, message, ct)));
            foreach (var message in terminal)
            {
                await DeliverAsync(handler, message, ct);
            }

            await AssertProjectionMatchesOrdersAsync(db, ct);
            Assert.Equal(24.68m, await db.OrderAnalytics.SumAsync(row => row.CompletedSalesAmount, ct));
            Assert.Equal(7, await db.ProcessedMessages.CountAsync(row => row.ConsumerName == OrderAnalyticsEventHandler.ConsumerName, ct));
        });

    private static async Task AssertProjectionMatchesOrdersAsync(RetailFlowDbContext db, CancellationToken ct)
    {
        var orders = await db.Orders.AsNoTracking().ToArrayAsync(ct);
        var rows = await db.OrderAnalytics.AsNoTracking().ToArrayAsync(ct);
        var expected = orders.OrderBy(order => order.Id).Select(order => (order.Id, order.StoreId, order.Status,
            order.CreatedAtUtc, order.ClosedAtUtc ?? order.CreatedAtUtc,
            order.Status == OrderStatus.Confirmed ? order.Items.Sum(item => item.LineTotal) : 0m));
        var actual = rows.OrderBy(row => row.OrderId).Select(row => (row.OrderId, row.StoreId, row.Status,
            row.CreatedAtUtc, row.StateChangedAtUtc, row.CompletedSalesAmount));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public Task UnrecognizedEventLeavesNoReceiptAndCannotPreventAValidDelivery() =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var seeded = await SeedOrdersAsync(db, options, ct);
            var confirmed = await ReadEventAsync(db, seeded.Confirmed, OrderConfirmed.EventType, ct);
            var handler = new OrderAnalyticsEventHandler(new PostgresProcessedMessages(options));
            var changed = confirmed with { Payload = JsonSerializer.SerializeToElement(new { storeId = Guid.NewGuid() }) };
            Assert.Equal(AuditDeliveryOutcome.Reject, await handler.HandleAsync(ToDelivery(changed), ct));
            Assert.Empty(await db.ProcessedMessages.ToListAsync(ct));
            Assert.Empty(await db.OrderAnalytics.ToListAsync(ct));

            await DeliverAsync(handler, confirmed, ct);
            Assert.Equal(24.68m, await db.OrderAnalytics.Select(row => row.CompletedSalesAmount).SingleAsync(ct));
        });

    [Fact]
    [Trait("Category", "RabbitMQ")]
    public async Task BrokerRoutesToIndependentConsumersAndReplayedReservationsPreserveTheSale()
    {
        await using var broker = new RabbitMqTestBroker();
        await broker.StartAsync();
        await database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var seeded = await SeedOrdersAsync(db, options, ct);
            var confirmed = await ReadEventAsync(db, seeded.Confirmed, OrderConfirmed.EventType, ct);
            var reserved = await ReadEventAsync(db, seeded.Confirmed, OrderReserved.EventType, ct);
            var marker = await ReadEventAsync(db, seeded.Reserved, OrderReserved.EventType, ct);
            using var host = CreateOrderConsumers(db, broker.ConnectionUri);
            await RabbitMqTopology.DeclareAsync(broker.ConnectionUri.AbsoluteUri, ct);
            var factory = new ConnectionFactory { Uri = broker.ConnectionUri, AutomaticRecoveryEnabled = false };
            await using var connection = await factory.CreateConnectionAsync(ct);
            await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(
                publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), ct);

            await host.StartAsync(ct);
            try
            {
                foreach (var message in new[] { confirmed, confirmed, reserved, marker })
                {
                    var delivery = ToDelivery(message);
                    await channel.BasicPublishAsync(RabbitMqTopology.EventsExchange, delivery.RoutingKey, mandatory: true,
                        new BasicProperties { MessageId = delivery.MessageId, CorrelationId = delivery.CorrelationId, Persistent = true },
                        delivery.Body, ct);
                }

                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                while (await db.ProcessedMessages.CountAsync(row => row.EventId == marker.EventId, deadline.Token) != 2)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(40), deadline.Token);
                }

                Assert.Equal(2, await db.ProcessedMessages.CountAsync(r => r.EventId == confirmed.EventId, ct));
                Assert.Equal(2, await db.ProcessedMessages.CountAsync(r => r.EventId == reserved.EventId, ct));
                var sale = await db.OrderAnalytics.AsNoTracking().SingleAsync(row => row.OrderId == seeded.Confirmed, ct);
                Assert.Equal(confirmed.EventId, sale.LastEventId);
                Assert.Equal(24.68m, sale.CompletedSalesAmount);
                Assert.Equal(2, await db.OrderAnalytics.CountAsync(ct));
            }
            finally
            {
                await host.StopAsync(CancellationToken.None);
            }
        });
    }

    private static IHost CreateOrderConsumers(RetailFlowDbContext db, Uri broker, IInterceptor? interceptor = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = db.Database.GetConnectionString(),
            ["Messaging:ConnectionUri"] = broker.AbsoluteUri,
            ["Messaging:ConsumerPrefetch"] = "1"
        });
        builder.Services.AddRetailFlowWorkerOptions(builder.Configuration);
        MessagingMetrics.AddTo(builder.Services);
        builder.Services.AddRetailFlowPersistence();
        builder.Services.AddScoped<IAuditEventHandler, ProcessedAuditEventHandler>();
        builder.Services.AddScoped<OrderAnalyticsEventHandler>();
        builder.Services.AddHostedService<RabbitMqAuditConsumer>();
        builder.Services.AddHostedService<RabbitMqOrderAnalyticsConsumer>();
        if (interceptor is not null)
        {
            builder.Services.ConfigureDbContext<RetailFlowDbContext>(o => o.AddInterceptors(interceptor));
        }

        return builder.Build();
    }

    private static async Task<(Guid Reserved, Guid Confirmed, Guid Cancelled, Guid Expired)> SeedOrdersAsync(
        RetailFlowDbContext db, DbContextOptions<RetailFlowDbContext> options, CancellationToken ct)
    {
        await db.Database.MigrateAsync(ct);
        var store = new Store(Guid.NewGuid(), "PROJ-NORTH", "North", "Tampa", "FL", "US", FirstCreatedAt);
        var second = new Store(Guid.NewGuid(), "PROJ-SOUTH", "South", "Tampa", "FL", "US", FirstCreatedAt);
        var product = new Product(Guid.NewGuid(), "PROJ-SKU", "Projection Product", null, 12.34m, FirstCreatedAt);
        var actor = new UserAccount
        {
            Id = Guid.NewGuid(),
            IdentityIssuer = "https://identity.invalid",
            IdentitySubject = "projection-operator",
            CreatedAt = FirstCreatedAt
        };
        db.AddRange(store, second, product, actor,
            new InventoryBalance(store.Id, product.Id, FirstCreatedAt, onHand: 30),
            new InventoryBalance(second.Id, product.Id, FirstCreatedAt, onHand: 20));
        await db.SaveChangesAsync(ct);

        var operations = Options.Create(new OperationalOptions());
        var create = new PostgresOrderCreation(new IdempotencyExecutor(options), operations);
        var reserved = await CreateAsync(store.Id, 1);
        var confirmed = await CreateAsync(store.Id, 2);
        var cancelled = await CreateAsync(store.Id, 3);
        var expired = await CreateAsync(second.Id, 4);

        var closure = new PostgresOrderClosure(db, options);
        Assert.Equal(OrderClosureOutcome.Closed, await closure.ConfirmAsync(actor.Id, store.Id, confirmed, Guid.NewGuid(), ct));
        Assert.Equal(OrderClosureOutcome.Closed, await closure.CancelAsync(actor.Id, store.Id, cancelled, Guid.NewGuid(), ct));
        var deadline = await db.Orders.Where(order => order.Id == expired).Select(order => order.ExpiresAtUtc).SingleAsync(ct);
        var clock = new DatabaseClock { UtcNow = deadline };
        var timed = new DbContextOptionsBuilder<RetailFlowDbContext>(options).AddInterceptors(clock).Options;
        await using var timedDb = new RetailFlowDbContext(timed);
        var expiry = new PostgresOrderClosure(timedDb, timed);
        Assert.Equal(OrderClosureOutcome.Closed, await expiry.ExpireAsync(new OrderExpiryCandidate(expired, second.Id, deadline), ct));
        return (reserved, confirmed, cancelled, expired);

        async Task<Guid> CreateAsync(Guid storeId, int quantity)
        {
            var result = await create.CreateAsync(actor.Id, storeId, Guid.NewGuid().ToString("N"), [(product.Id, quantity)], Guid.NewGuid(), ct);
            return Assert.IsType<Guid>(result.Response?.OrderId);
        }
    }

    private static async Task<IntegrationEventEnvelope> ReadEventAsync(RetailFlowDbContext db, Guid orderId, string eventType, CancellationToken ct)
    {
        var row = await db.OutboxEvents.AsNoTracking().SingleAsync(item => item.OrderId == orderId && item.EventType == eventType, ct);
        using var payload = JsonDocument.Parse(row.Payload);
        return new IntegrationEventEnvelope(row.EventId, row.EventType, row.SchemaVersion, row.AggregateId, row.CreatedAtUtc,
            payload.RootElement.GetProperty("correlationId").GetGuid(), payload.RootElement.Clone());
    }

    private static async Task DeliverAsync(OrderAnalyticsEventHandler handler, IntegrationEventEnvelope message, CancellationToken ct) =>
        Assert.Equal(AuditDeliveryOutcome.Acknowledge, await handler.HandleAsync(ToDelivery(message), ct));

    private static AuditDelivery ToDelivery(IntegrationEventEnvelope message) => new(message.EventType, message.EventId.ToString("D"),
        message.CorrelationId.ToString("D"), "application/json", false,
        JsonSerializer.SerializeToUtf8Bytes(message, IntegrationEventJsonContext.Default.IntegrationEventEnvelope));
}
