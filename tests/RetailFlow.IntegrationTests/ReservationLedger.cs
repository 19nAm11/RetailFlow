using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using RetailFlow.Infrastructure.Persistence;
using Xunit;

namespace RetailFlow.IntegrationTests;

// Each test starts with no outstanding holds. Every persisted unit must come from a successful cart.
internal static class ReservationLedger
{
    internal const int ReorderThreshold = 2;
    internal sealed record Stock(Guid ProductId, string Sku, int OnHand);
    internal sealed record Winner(Guid StoreId, Guid OrderId, string Key, Guid CorrelationId, (Guid ProductId, int Quantity)[] Lines);

    internal static async Task<InventoryBalance[]> AssertCommittedEffectsAsync(RetailFlowDbContext db, Guid actorId,
        IReadOnlyDictionary<Guid, Stock[]> opening, Winner[] committed, CancellationToken ct)
    {
        var history = await db.OrderEvents.AsNoTracking().ToDictionaryAsync(row => row.OrderId, ct);
        Assert.Equal(committed.Length, history.Count);
        Assert.Equal(committed.Length, committed.Select(row => row.OrderId).Distinct().Count());
        Assert.Equal(committed.Length, committed.Select(row => row.Key).Distinct().Count());
        var orders = (await db.Orders.AsNoTracking().ToListAsync(ct)).ToDictionary(row => row.Id);
        var bindings = (await db.IdempotencyRecords.AsNoTracking().ToListAsync(ct)).ToDictionary(row => row.IdempotencyKey);
        var events = (await db.OutboxEvents.AsNoTracking().ToListAsync(ct)).ToDictionary(row => row.OrderId!.Value);
        var reservations = (await db.StockReservations.AsNoTracking().ToListAsync(ct)).ToDictionary(row => (row.OrderId, row.ProductId));
        var movements = (await db.InventoryMovements.AsNoTracking().ToListAsync(ct)).ToDictionary(row => (row.OrderId!.Value, row.ProductId));
        var expectedLines = committed.Sum(attempt => attempt.Lines.Length);
        Assert.Equal(committed.Length, orders.Count);
        Assert.Equal(committed.Length, bindings.Count);
        Assert.Equal(committed.Length, events.Count);
        Assert.Equal(expectedLines, reservations.Count);
        Assert.Equal(expectedLines, movements.Count);

        foreach (var attempt in committed)
        {
            var storeId = attempt.StoreId;
            var order = orders[attempt.OrderId];
            var recorded = history[order.Id];
            Assert.Equal((OrderReserved.EventType, actorId, attempt.CorrelationId, order.CreatedAtUtc),
                (recorded.EventType, recorded.ActorUserId, recorded.CorrelationId, recorded.OccurredAtUtc));
            Assert.Equal((OrderStatus.Reserved, storeId, actorId), (order.Status, order.StoreId, order.CreatedByUserId));
            Assert.Equal(attempt.Lines.OrderBy(line => line.ProductId),
                order.Items.OrderBy(item => item.ProductId).Select(item => (item.ProductId, item.Quantity)));
            var binding = bindings[attempt.Key];
            Assert.Equal((order.Id, "completed", 201, storeId, actorId),
                (binding.OrderId, binding.Status, binding.ResponseStatus, binding.StoreId, binding.ActorUserId));
            var message = events[order.Id];
            Assert.Equal((OrderReserved.EventType, order.Id, storeId), (message.EventType, message.AggregateId, message.StoreId));
            Assert.Equal(new OrderReserved(order.Id, storeId, actorId, attempt.CorrelationId, order.ExpiresAtUtc),
                JsonSerializer.Deserialize<OrderReserved>(message.Payload, JsonSerializerOptions.Web));

            foreach (var (productId, quantity) in attempt.Lines)
            {
                var reservation = reservations[(order.Id, productId)];
                Assert.Equal((storeId, quantity, StockReservationState.Active), (reservation.StoreId, reservation.Quantity, reservation.State));
                var movement = movements[(order.Id, productId)];
                Assert.Equal((InventoryMovementKind.Reserve, message.EventId, attempt.CorrelationId, storeId, actorId, quantity),
                    (movement.Kind, movement.EventId, movement.CorrelationId, movement.StoreId, movement.ActorUserId, movement.ReservedDelta));
            }
        }

        var balances = await db.Inventory.AsNoTracking().ToArrayAsync(ct);
        Assert.Equal(opening.Values.Sum(rows => rows.Length), balances.Length);
        foreach (var (storeId, sku) in opening.SelectMany(pair => pair.Value.Select(row => (pair.Key, row))))
        {
            var balance = Assert.Single(balances, row => row.ProductId == sku.ProductId && row.StoreId == storeId);
            var expectedReserved = committed.Where(row => row.StoreId == storeId).SelectMany(attempt => attempt.Lines)
                .Where(line => line.ProductId == sku.ProductId).Sum(line => line.Quantity);
            Assert.Equal((sku.OnHand, expectedReserved, sku.OnHand - expectedReserved), (balance.OnHand, balance.Reserved, balance.Available));
            Assert.InRange(balance.Reserved, 0, balance.OnHand);
            Assert.Equal(ReorderThreshold, balance.ReorderThreshold);

            var reserved = 0;
            foreach (var movement in movements.Values.Where(row => row.StoreId == storeId && row.ProductId == sku.ProductId).OrderBy(row => row.ReservedBefore))
            {
                Assert.Equal((sku.OnHand, sku.OnHand, reserved), (movement.OnHandBefore, movement.OnHandAfter, movement.ReservedBefore));
                Assert.InRange(movement.ReservedAfter, reserved + 1, sku.OnHand);
                reserved = movement.ReservedAfter;
            }

            Assert.Equal(balance.Reserved, reserved);
        }

        return balances;
    }
}
