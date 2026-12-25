using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Infrastructure.Persistence.Entities;
using Xunit;

namespace RetailFlow.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
[Trait("Category", "PostgreSql")]
public sealed class MessagingPersistenceTests(PostgreSqlTestDatabase database)
{
    private static readonly DateTime CreatedAt = new(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public Task DifferentConsumersCanRecordTheSameEventIndependently() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            var eventId = Guid.NewGuid();
            await using (var setup = new RetailFlowDbContext(options))
            {
                await setup.Database.MigrateAsync(cancellationToken);
                setup.ProcessedMessages.AddRange(Receipt("inventory-audit", eventId), Receipt("reporting", eventId),
                    Receipt("inventory-audit", Guid.NewGuid()));
                await setup.SaveChangesAsync(cancellationToken);
            }

            await using var db = new RetailFlowDbContext(options);
            var receipts = await db.ProcessedMessages.Where(receipt => receipt.EventId == eventId)
                .OrderBy(receipt => receipt.ConsumerName).ToListAsync(cancellationToken);
            Assert.Equal(new[] { "inventory-audit", "reporting" }, receipts.Select(receipt => receipt.ConsumerName));
            Assert.All(receipts, receipt =>
            {
                Assert.Equal("inventory.adjusted", receipt.EventType);
                Assert.Equal(1, receipt.SchemaVersion);
                Assert.Equal("applied", receipt.ResultCode);
                Assert.Equal(CreatedAt, receipt.ProcessedAtUtc);
            });
            Assert.False(await db.OutboxEvents.AnyAsync(cancellationToken));

            var duplicate = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO retailflow.processed_messages (consumer_name, event_id, event_type, schema_version, processed_at, result_code)
                VALUES ('inventory-audit', {eventId}, 'inventory.adjusted', 1, {CreatedAt}, 'applied');
                """, cancellationToken));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);
            Assert.Equal("pk_processed_messages", duplicate.ConstraintName);
        });

    [Fact]
    public Task OutboxRoundTripsItsEnvelopeAndDeliveryMetadata() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var message = await SeedInventoryEventAsync(db, cancellationToken);
            var claimToken = Guid.NewGuid();
            var claimedAt = CreatedAt.AddSeconds(1);

            message.AttemptCount = 1;
            message.ClaimToken = claimToken;
            message.ClaimedAtUtc = claimedAt;
            message.DispatchAfterAtUtc = claimedAt.AddMinutes(1);
            await db.SaveChangesAsync(cancellationToken);

            var leased = await db.OutboxEvents.AsNoTracking().SingleAsync(cancellationToken);
            Assert.Equal(claimToken, leased.ClaimToken);
            Assert.Equal(claimedAt, leased.ClaimedAtUtc);
            Assert.Equal(claimedAt.AddMinutes(1), leased.DispatchAfterAtUtc);

            message.PublishedAtUtc = claimedAt.AddSeconds(1);
            message.ClaimToken = null;
            message.ClaimedAtUtc = null;
            await db.SaveChangesAsync(cancellationToken);

            var published = await db.OutboxEvents.AsNoTracking().SingleAsync(cancellationToken);
            Assert.Equal(message.EventId, published.EventId);
            Assert.Equal(message.StoreId, published.AggregateId);
            Assert.Equal("inventory.adjusted", published.EventType);
            Assert.Equal(1, published.SchemaVersion);
            Assert.Equal(CreatedAt, published.CreatedAtUtc);
            Assert.Equal(1, published.AttemptCount);
            Assert.Equal(claimedAt.AddSeconds(1), published.PublishedAtUtc);
            Assert.Null(published.ClaimToken);
            Assert.Null(published.ClaimedAtUtc);
            using var payload = JsonDocument.Parse(published.Payload);
            Assert.Equal(2, payload.RootElement.GetProperty("quantityDelta").GetInt32());
        });

    [Theory]
    [InlineData("[]", 1, "ck_outbox_events_payload_object")]
    [InlineData("{}", 0, "ck_outbox_events_version")]
    public Task OutboxRejectsInvalidEnvelopes(string payload, int version, string constraint) =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync(cancellationToken);
            var store = new Store(Guid.NewGuid(), "STORE-01", "Store", "Tampa", "FL", "US", CreatedAt);
            db.Stores.Add(store);
            await db.SaveChangesAsync(cancellationToken);

            var failure = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO retailflow.outbox_events (event_id, aggregate_id, store_id, event_type, schema_version, payload, occurred_at, dispatch_after_at)
                VALUES ({Guid.NewGuid()}, {store.Id}, {store.Id}, 'inventory.adjusted', {version}, {payload}::jsonb, {CreatedAt}, {CreatedAt});
                """, cancellationToken));
            Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
            Assert.Equal(constraint, failure.ConstraintName);
        });

    [Fact]
    public Task OutboxProtectsTheEnvelopeAndRejectsAnIncompleteClaim() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var message = await SeedInventoryEventAsync(db, cancellationToken);

            var invalidClaim = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE retailflow.outbox_events SET claim_token = {Guid.NewGuid()}, attempt_count = 1 WHERE event_id = {message.EventId};
                """, cancellationToken));
            Assert.Equal(PostgresErrorCodes.CheckViolation, invalidClaim.SqlState);
            Assert.Equal("ck_outbox_events_claim", invalidClaim.ConstraintName);

            var changedPayload = "{\"quantityDelta\":42}";
            var rewrite = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE retailflow.outbox_events SET payload = {changedPayload}::jsonb WHERE event_id = {message.EventId};
                """, cancellationToken));
            Assert.Equal(PostgresErrorCodes.CheckViolation, rewrite.SqlState);

            var traceRewrite = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE retailflow.outbox_events SET trace_parent = '00-11111111111111111111111111111111-2222222222222222-01'
                WHERE event_id = {message.EventId};
                """, cancellationToken));
            Assert.Equal(PostgresErrorCodes.CheckViolation, traceRewrite.SqlState);

            message.AttemptCount = 1;
            message.QuarantinedAtUtc = CreatedAt.AddMinutes(1);
            message.LastErrorCode = "payload-rejected";
            await db.SaveChangesAsync(cancellationToken);
            var quarantined = await db.OutboxEvents.AsNoTracking().SingleAsync(cancellationToken);
            Assert.Equal("payload-rejected", quarantined.LastErrorCode);
            Assert.Equal(CreatedAt.AddMinutes(1), quarantined.QuarantinedAtUtc);
            Assert.Null(quarantined.PublishedAtUtc);
        });

    [Fact]
    public Task AnOrderHasOneCreationAndOneTerminalEventWithinItsStore() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync(cancellationToken);
            var store = new Store(Guid.NewGuid(), "STORE-01", "Store", "Tampa", "FL", "US", CreatedAt);
            var otherStore = new Store(Guid.NewGuid(), "STORE-02", "Store", "Tampa", "FL", "US", CreatedAt);
            var product = new Product(Guid.NewGuid(), "SKU-01", "Product", null, 1m, CreatedAt);
            var user = new UserAccount
            {
                Id = Guid.NewGuid(),
                IdentityIssuer = "https://identity.invalid",
                IdentitySubject = "outbox-test",
                CreatedAt = CreatedAt
            };
            var balance = new InventoryBalance(store.Id, product.Id, CreatedAt, onHand: 5);
            var order = new Order(Guid.NewGuid(), store.Id, user.Id, CreatedAt, CreatedAt.AddMinutes(15),
                [new OrderItem(product.Id, 1, product.UnitPrice)]);
            db.AddRange(store, otherStore, product, user, balance, order);
            await db.SaveChangesAsync(cancellationToken);

            var wrongStore = await Assert.ThrowsAsync<PostgresException>(() => InsertOrderEventAsync(db, "order.created",
                otherStore.Id, order.Id, cancellationToken));
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, wrongStore.SqlState);
            Assert.Equal("fk_outbox_events_orders", wrongStore.ConstraintName);

            await InsertOrderEventAsync(db, "order.created", store.Id, order.Id, cancellationToken);
            await InsertOrderEventAsync(db, "order.confirmed", store.Id, order.Id, cancellationToken);
            var duplicateCreate = await Assert.ThrowsAsync<PostgresException>(() => InsertOrderEventAsync(db, "order.reserved",
                store.Id, order.Id, cancellationToken));
            var duplicateTerminal = await Assert.ThrowsAsync<PostgresException>(() => InsertOrderEventAsync(db, "order.cancelled",
                store.Id, order.Id, cancellationToken));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicateCreate.SqlState);
            Assert.Equal("ux_outbox_events_order_created", duplicateCreate.ConstraintName);
            Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicateTerminal.SqlState);
            Assert.Equal("ux_outbox_events_order_terminal", duplicateTerminal.ConstraintName);
        });

    private static ProcessedMessage Receipt(string consumer, Guid eventId) => new()
    {
        ConsumerName = consumer,
        EventId = eventId,
        EventType = "inventory.adjusted",
        SchemaVersion = 1,
        ProcessedAtUtc = CreatedAt,
        ResultCode = "applied"
    };

    private static async Task<OutboxEvent> SeedInventoryEventAsync(RetailFlowDbContext db, CancellationToken cancellationToken)
    {
        await db.Database.MigrateAsync(cancellationToken);
        var store = new Store(Guid.NewGuid(), "STORE-01", "Store", "Tampa", "FL", "US", CreatedAt);
        var message = new OutboxEvent
        {
            EventId = Guid.NewGuid(),
            AggregateId = store.Id,
            StoreId = store.Id,
            EventType = "inventory.adjusted",
            SchemaVersion = 1,
            Payload = """{"quantityDelta":2}""",
            CreatedAtUtc = CreatedAt,
            DispatchAfterAtUtc = CreatedAt
        };
        db.AddRange(store, message);
        await db.SaveChangesAsync(cancellationToken);
        return message;
    }

    private static Task<int> InsertOrderEventAsync(RetailFlowDbContext db, string eventType, Guid storeId, Guid orderId,
        CancellationToken cancellationToken) => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO retailflow.outbox_events (event_id, aggregate_id, store_id, order_id, event_type, schema_version, payload, occurred_at, dispatch_after_at)
            VALUES ({Guid.NewGuid()}, {orderId}, {storeId}, {orderId}, {eventType}, 1, jsonb_build_object(), {CreatedAt}, {CreatedAt});
            """, cancellationToken);
}
