using System.Text.Json;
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
public sealed class OrderEventHistoryPersistenceTests(PostgreSqlTestDatabase database)
{
    [Fact]
    public Task MigrationBackfillsLegacyTransitionsAndProtectsHistory() => database.RunAsync(async (options, ct) =>
    {
        await using var db = new RetailFlowDbContext(options);
        await db.Database.MigrateAsync("20261210172215_ScopeOrderKeysToCaller", ct);
        var createdAt = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
        var store = new Store(Guid.NewGuid(), "HISTORY", "History Store", "Tampa", "FL", "US", createdAt);
        var actor = new UserAccount
        {
            Id = Guid.NewGuid(),
            IdentityIssuer = "https://identity.invalid",
            IdentitySubject = "history",
            CreatedAt = createdAt
        };
        var product = new Product(Guid.NewGuid(), "HISTORY", "History Product", null, 1m, createdAt);
        var balance = new InventoryBalance(store.Id, product.Id, createdAt, onHand: 10, reserved: 3);
        db.AddRange(store, actor, product, balance);
        await db.SaveChangesAsync(ct);

        var reserved = new Order(Guid.NewGuid(), store.Id, actor.Id, createdAt, createdAt.AddMinutes(15),
            [new OrderItem(product.Id, 2, product.UnitPrice)]);
        var expired = new Order(Guid.NewGuid(), store.Id, actor.Id, createdAt, createdAt.AddMinutes(15),
            [new OrderItem(product.Id, 1, product.UnitPrice)]);
        var envelopeCorrelation = Guid.NewGuid();
        var movementCorrelation = Guid.NewGuid();
        db.AddRange(reserved, expired, new StockReservation(reserved, balance), new StockReservation(expired, balance));
        await db.SaveChangesAsync(ct);
        await InsertLegacyOutboxAsync(Guid.NewGuid(), reserved.Id, "order.created",
            JsonSerializer.Serialize(new { correlationId = envelopeCorrelation }), createdAt);
        expired.Expire(expired.ExpiresAtUtc);
        var expiryEventId = Guid.NewGuid();
        await InsertLegacyOutboxAsync(expiryEventId, expired.Id, OrderExpired.EventType, "{}", expired.ExpiresAtUtc);
        db.InventoryMovements.Add(balance.ApplyMovement(Guid.NewGuid(), InventoryMovementKind.Release, 1, null,
            movementCorrelation, expired.ExpiresAtUtc, workerName: "legacy-expirer", orderId: expired.Id, eventId: expiryEventId));
        await db.SaveChangesAsync(ct);

        await db.Database.MigrateAsync(ct);
        Assert.Null(await db.OutboxEvents.Where(row => row.EventId == expiryEventId)
            .Select(row => row.TraceParent).SingleAsync(ct));
        var events = await db.OrderEvents.AsNoTracking().OrderBy(row => row.Sequence).ToArrayAsync(ct);
        Assert.Equal(3, events.Length);
        var reservedEvent = Assert.Single(events, row => row.OrderId == reserved.Id);
        Assert.Equal(((short)1, OrderReserved.EventType, createdAt, actor.Id, (string?)null, envelopeCorrelation),
            (reservedEvent.Sequence, reservedEvent.EventType, reservedEvent.OccurredAtUtc, reservedEvent.ActorUserId,
                reservedEvent.ProcessName, reservedEvent.CorrelationId));
        var expiredEvents = events.Where(row => row.OrderId == expired.Id).ToArray();
        Assert.Equal(OrderReserved.EventType, expiredEvents[0].EventType);
        Assert.Null(expiredEvents[0].CorrelationId);
        Assert.Equal(((short)2, OrderExpired.EventType, expired.ExpiresAtUtc, (Guid?)null, "legacy-expirer", movementCorrelation),
            (expiredEvents[1].Sequence, expiredEvents[1].EventType, expiredEvents[1].OccurredAtUtc, expiredEvents[1].ActorUserId,
                expiredEvents[1].ProcessName, expiredEvents[1].CorrelationId));

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE retailflow.outbox_events SET published_at = occurred_at, attempt_count = 1 WHERE order_id = {reserved.Id}
            """, ct);
        Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM retailflow.outbox_events WHERE order_id = {reserved.Id}
            """, ct));
        Assert.Equal(envelopeCorrelation, await db.OrderEvents.Where(row => row.OrderId == reserved.Id)
            .Select(row => row.CorrelationId).SingleAsync(ct));

        var rebuild = await new PostgresAnalyticsRebuild(db).RunAsync(Guid.NewGuid(),
            new AnalyticsRebuildRequest(db.Database.GetDbConnection().Database, "test-operator", "CHG-1042"), ct);
        Assert.True(rebuild.Applied);
        Assert.Equal(1, rebuild.MissingEventIds);
        var rebuiltReservation = await db.OrderAnalytics.SingleAsync(row => row.OrderId == reserved.Id, ct);
        Assert.Equal(OrderStatus.Reserved, rebuiltReservation.Status);
        Assert.Equal(createdAt, rebuiltReservation.StateChangedAtUtc);
        Assert.Null(rebuiltReservation.LastEventId);

        var mismatch = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO retailflow.order_events (order_id, sequence, event_type, occurred_at, actor_user_id, correlation_id)
            VALUES ({reserved.Id}, 2, 'order.confirmed', {createdAt}, {actor.Id}, {Guid.NewGuid()})
            """, ct));
        Assert.Equal("ck_order_events_transition", mismatch.ConstraintName);

        foreach (var sql in new[]
        {
            "UPDATE retailflow.order_events SET sequence = sequence",
            "DELETE FROM retailflow.order_events",
            "TRUNCATE retailflow.order_events"
        })
        {
            var rejected = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync(sql, ct));
            Assert.Equal(PostgresErrorCodes.CheckViolation, rejected.SqlState);
        }

        Assert.Equal(3, await db.OrderEvents.CountAsync(ct));

        // Seed the historical schema explicitly. The current EF mapping includes the later trace_parent column.
        Task<int> InsertLegacyOutboxAsync(Guid eventId, Guid orderId, string eventType, string payload, DateTime occurredAt) =>
            db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO retailflow.outbox_events (event_id, aggregate_id, order_id, store_id, event_type,
                    schema_version, payload, occurred_at, dispatch_after_at)
                VALUES ({eventId}, {orderId}, {orderId}, {store.Id}, {eventType}, 1, {payload}::jsonb, {occurredAt}, {occurredAt})
                """, ct);
    });
}
