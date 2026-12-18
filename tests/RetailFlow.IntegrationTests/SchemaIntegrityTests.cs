using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RetailFlow.Application.Orders;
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
public sealed class SchemaIntegrityTests(PostgreSqlTestDatabase database)
{
    private static readonly DateTime CreatedAt = new(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public Task AllApplicationForeignKeysRestrictDeletionAndPreserveReferencesOnUpdates() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync(cancellationToken);
            var unsafeForeignKeys = await db.Database.SqlQueryRaw<string>("""
                SELECT constraint_info.conname::text AS "Value"
                FROM pg_constraint constraint_info JOIN pg_namespace schema_info ON schema_info.oid = constraint_info.connamespace
                WHERE schema_info.nspname = 'retailflow' AND constraint_info.contype = 'f'
                    AND (constraint_info.confdeltype <> 'r' OR constraint_info.confupdtype NOT IN ('a', 'r') OR constraint_info.condeferrable)
                """).ToListAsync(cancellationToken);

            Assert.Empty(unsafeForeignKeys);
        });

    [Fact]
    public Task OrderMovementsCheckScopedLinksQuantityAndUniqueness() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync(cancellationToken);
            var (order, balance) = await SeedOrderAsync(db, cancellationToken);
            var otherOrder = new Order(Guid.NewGuid(), order.StoreId, order.CreatedByUserId, CreatedAt, order.ExpiresAtUtc,
                [new OrderItem(balance.ProductId, 3, 1m)]);
            var created = OrderEvent(order, "order.created", CreatedAt);
            var otherEvent = OrderEvent(otherOrder, "order.created", CreatedAt);
            db.AddRange(otherOrder, created, otherEvent);
            await db.SaveChangesAsync(cancellationToken);

            var wrongOrder = await Assert.ThrowsAsync<PostgresException>(() => InsertMovementAsync(db,
                order, otherEvent.EventId, balance.ProductId, "reserve", 0, 3, 10, cancellationToken));
            var wrongQuantity = await Assert.ThrowsAsync<PostgresException>(() => InsertMovementAsync(db,
                order, created.EventId, balance.ProductId, "reserve", 0, 2, 10, cancellationToken));
            Assert.Equal(PostgresErrorCodes.CheckViolation, wrongOrder.SqlState);
            Assert.Equal("tr_inventory_movements_check_links", wrongOrder.ConstraintName);
            Assert.Equal(PostgresErrorCodes.CheckViolation, wrongQuantity.SqlState);
            Assert.Equal("tr_inventory_movements_check_links", wrongQuantity.ConstraintName);

            balance.ApplyMovement(Guid.NewGuid(), InventoryMovementKind.Reserve, 3, null, Guid.NewGuid(), CreatedAt,
                order.CreatedByUserId, orderId: order.Id, eventId: created.EventId);
            await db.SaveChangesAsync(cancellationToken);

            var duplicateReserve = await Assert.ThrowsAsync<PostgresException>(() => InsertMovementAsync(db,
                order, created.EventId, balance.ProductId, "reserve", 0, 3, 10, cancellationToken));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicateReserve.SqlState);
            Assert.Equal("ux_inventory_movements_reserve", duplicateReserve.ConstraintName);

            var closedAt = CreatedAt.AddMinutes(1);
            Assert.True(order.Confirm(order.CreatedByUserId, closedAt));
            var terminal = OrderEvent(order, "order.confirmed", closedAt);
            db.OutboxEvents.Add(terminal);
            balance.ApplyMovement(Guid.NewGuid(), InventoryMovementKind.Confirm, 3, null, Guid.NewGuid(), closedAt,
                order.CreatedByUserId, orderId: order.Id, eventId: terminal.EventId);
            await db.SaveChangesAsync(cancellationToken);

            var duplicateTerminal = await Assert.ThrowsAsync<PostgresException>(() => InsertMovementAsync(db,
                order, terminal.EventId, balance.ProductId, "confirm", 3, 0, 7, cancellationToken));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicateTerminal.SqlState);
            Assert.Equal("ux_inventory_movements_terminal", duplicateTerminal.ConstraintName);
            Assert.Equal(2, await db.InventoryMovements.CountAsync(row => row.OrderId == order.Id, cancellationToken));
        });

    [Fact]
    public Task LegacyMovementRowsSurviveTheUpgradeAndAnOutboxForeignKeyEnforcesStoreScope() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync("20261208200017_HardenExternalIdentityAccess", cancellationToken);
            var (order, balance) = await SeedOrderAsync(db, cancellationToken);
            var legacyId = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO retailflow.inventory_movements (id, store_id, product_id, kind, actor_user_id, correlation_id,
                    occurred_at, reason, on_hand_before, on_hand_after, reserved_before, reserved_after)
                VALUES ({legacyId}, {balance.StoreId}, {balance.ProductId}, 'receipt', {order.CreatedByUserId}, {Guid.NewGuid()},
                    {CreatedAt}, 'Opening stock', 0, 10, 0, 0);
                """, cancellationToken);
            await db.Database.MigrateAsync(cancellationToken);

            var legacy = await db.InventoryMovements.SingleAsync(cancellationToken);
            Assert.Equal(legacyId, legacy.Id);
            Assert.Equal("Opening stock", legacy.Reason);
            Assert.Equal((0, 0, 10, 0), (legacy.OnHandBefore, legacy.ReservedBefore, legacy.OnHandAfter, legacy.ReservedAfter));
            Assert.Null(legacy.EventId);
            Assert.Null(legacy.OrderId);

            var otherStore = new Store(Guid.NewGuid(), "SOUTH", "Other Store", "Tampa", "FL", "US", CreatedAt);
            var otherBalance = new InventoryBalance(otherStore.Id, balance.ProductId, CreatedAt, onHand: 10);
            var message = new OutboxEvent
            {
                EventId = Guid.NewGuid(),
                AggregateId = balance.StoreId,
                StoreId = balance.StoreId,
                EventType = "inventory.adjusted",
                SchemaVersion = 1,
                Payload = "{}",
                CreatedAtUtc = CreatedAt,
                DispatchAfterAtUtc = CreatedAt
            };
            db.AddRange(otherStore, otherBalance, message);
            await db.SaveChangesAsync(cancellationToken);

            var mismatch = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO retailflow.inventory_movements (id, store_id, product_id, event_id, kind, actor_user_id, correlation_id,
                    occurred_at, reason, on_hand_before, on_hand_after, reserved_before, reserved_after)
                VALUES ({Guid.NewGuid()}, {otherStore.Id}, {balance.ProductId}, {message.EventId}, 'receipt', {order.CreatedByUserId},
                    {Guid.NewGuid()}, {CreatedAt}, 'Cross-store movement', 10, 11, 0, 0);
                """, cancellationToken));
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, mismatch.SqlState);
            Assert.Equal("fk_inventory_movements_outbox_event", mismatch.ConstraintName);
        });

    [Fact]
    public Task AuditAndRetainedTransactionRowsRejectDestructiveChanges() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync(cancellationToken);
            var (order, balance) = await SeedOrderAsync(db, cancellationToken);
            var eventRow = OrderEvent(order, "order.created", CreatedAt);
            var auditId = Guid.NewGuid();
            db.AddRange(eventRow, new AccessAuditEntry
            {
                Id = auditId,
                ActorUserId = order.CreatedByUserId,
                TargetUserId = order.CreatedByUserId,
                StoreId = balance.StoreId,
                Action = "membership.granted",
                Outcome = "succeeded",
                Details = "{}",
                OccurredAt = CreatedAt
            });
            await db.SaveChangesAsync(cancellationToken);
            var scope = new IdempotencyScope(order.CreatedByUserId, order.StoreId, OrderCreationRequestHash.Operation, "schema-review");
            await new IdempotencyExecutor(options).ExecuteAsync(scope, SHA256.HashData("order"u8),
                (_, _) => Task.FromResult(new IdempotencyResponse(201, OrderId: order.Id)), cancellationToken);

            var invalidAudit = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO retailflow.access_audit (id, actor_user_id, target_user_id, action, outcome, details, occurred_at)
                VALUES ({Guid.NewGuid()}, {order.CreatedByUserId}, {order.CreatedByUserId}, 'membership.revoked', 'succeeded', jsonb_build_object(), {CreatedAt});
                """, cancellationToken));
            Assert.Equal("ck_access_audit_membership_store", invalidAudit.ConstraintName);

            var deleteAudit = await Assert.ThrowsAsync<PostgresException>(() => db.AccessAudit.ExecuteDeleteAsync(cancellationToken));
            var updateAudit = await Assert.ThrowsAsync<PostgresException>(() => db.AccessAudit.ExecuteUpdateAsync(change =>
                change.SetProperty(row => row.Outcome, "denied"), cancellationToken));
            var deleteEvent = await Assert.ThrowsAsync<PostgresException>(() => db.OutboxEvents.ExecuteDeleteAsync(cancellationToken));
            var deleteBinding = await Assert.ThrowsAsync<PostgresException>(() => db.IdempotencyRecords.ExecuteDeleteAsync(cancellationToken));
            Assert.All(new[] { deleteAudit, updateAudit, deleteEvent, deleteBinding }, failure =>
                Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState));

            balance.ApplyMovement(Guid.NewGuid(), InventoryMovementKind.Reserve, 3, null, Guid.NewGuid(), CreatedAt,
                order.CreatedByUserId, orderId: order.Id, eventId: eventRow.EventId);
            eventRow.AttemptCount = 1;
            eventRow.PublishedAtUtc = CreatedAt.AddSeconds(1);
            await db.SaveChangesAsync(cancellationToken);

            var linkedEvent = await Assert.ThrowsAsync<PostgresException>(() => db.OutboxEvents.ExecuteDeleteAsync(cancellationToken));
            Assert.Contains(linkedEvent.SqlState, new[] { PostgresErrorCodes.RestrictViolation, PostgresErrorCodes.ForeignKeyViolation });
            Assert.Equal("fk_inventory_movements_outbox_event", linkedEvent.ConstraintName);
            Assert.Equal(auditId, (await db.AccessAudit.AsNoTracking().SingleAsync(cancellationToken)).Id);
        });

    private static async Task<(Order Order, InventoryBalance Balance)> SeedOrderAsync(RetailFlowDbContext db, CancellationToken cancellationToken)
    {
        var store = new Store(Guid.NewGuid(), "NORTH", "North Store", "Tampa", "FL", "US", CreatedAt);
        var product = new Product(Guid.NewGuid(), "SKU-01", "Product", null, 1m, CreatedAt);
        var actor = new UserAccount
        {
            Id = Guid.NewGuid(),
            IdentityIssuer = "https://identity.invalid",
            IdentitySubject = "schema-test",
            CreatedAt = CreatedAt
        };
        var balance = new InventoryBalance(store.Id, product.Id, CreatedAt, onHand: 10);
        var order = new Order(Guid.NewGuid(), store.Id, actor.Id, CreatedAt, CreatedAt.AddMinutes(15), [new OrderItem(product.Id, 3, 1m)]);
        db.AddRange(store, product, actor, balance, order, new StockReservation(order, balance));
        await db.SaveChangesAsync(cancellationToken);
        return (order, balance);
    }

    private static OutboxEvent OrderEvent(Order order, string eventType, DateTime occurredAt) => new()
    {
        EventId = Guid.NewGuid(),
        AggregateId = order.Id,
        StoreId = order.StoreId,
        OrderId = order.Id,
        EventType = eventType,
        SchemaVersion = 1,
        Payload = "{}",
        CreatedAtUtc = occurredAt,
        DispatchAfterAtUtc = occurredAt
    };

    private static Task<int> InsertMovementAsync(RetailFlowDbContext db, Order order, Guid eventId, Guid productId, string kind,
        int reservedBefore, int reservedAfter, int onHandAfter, CancellationToken cancellationToken) => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO retailflow.inventory_movements (id, store_id, product_id, order_id, event_id, kind, actor_user_id, correlation_id,
                occurred_at, on_hand_before, on_hand_after, reserved_before, reserved_after)
            VALUES ({Guid.NewGuid()}, {order.StoreId}, {productId}, {order.Id}, {eventId}, {kind}, {order.CreatedByUserId},
                {Guid.NewGuid()}, {CreatedAt}, 10, {onHandAfter}, {reservedBefore}, {reservedAfter});
            """, cancellationToken);
}
