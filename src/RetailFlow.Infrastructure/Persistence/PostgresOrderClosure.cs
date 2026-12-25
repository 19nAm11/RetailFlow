using System.Data;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Application.Events;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using RetailFlow.Infrastructure.Persistence.Entities;

namespace RetailFlow.Infrastructure.Persistence;

public enum OrderClosureOutcome
{
    Closed,
    NotFound,
    StoreUnavailable,
    InvalidState,
    DeadlineReached,
    NotDue,
    InsufficientStock,
    ReservationConflict,
    AlreadyConfirmed
}

public sealed record OrderExpiryCandidate(Guid OrderId, Guid StoreId, DateTime ExpiresAtUtc);

public sealed class PostgresOrderClosure(RetailFlowDbContext readDb, DbContextOptions<RetailFlowDbContext> options,
    IntegrationEventJsonContext? eventJson = null)
{
    private const string ExpiryWorkerName = "order-expiry";

    /// <summary>Confirms an order for an already authorized actor and store.</summary>
    public async Task<OrderClosureOutcome> ConfirmAsync(Guid actorId, Guid storeId, Guid orderId, Guid correlationId,
        CancellationToken cancellationToken)
    {
        var result = await ConfirmWithReplayAsync(actorId, storeId, orderId, correlationId, cancellationToken);
        return result == OrderClosureOutcome.AlreadyConfirmed ? OrderClosureOutcome.Closed : result;
    }

    // Preserve idempotent success for existing callers while distinguishing a newly committed transition.
    public Task<OrderClosureOutcome> ConfirmWithReplayAsync(Guid actorId, Guid storeId, Guid orderId, Guid correlationId,
        CancellationToken cancellationToken) =>
        CloseAsync(actorId, storeId, orderId, correlationId, OrderStatus.Confirmed, cancellationToken);

    /// <summary>Cancels an order for an already authorized actor and store.</summary>
    public Task<OrderClosureOutcome> CancelAsync(Guid actorId, Guid storeId, Guid orderId, Guid correlationId,
        CancellationToken cancellationToken) =>
        CloseAsync(actorId, storeId, orderId, correlationId, OrderStatus.Cancelled, cancellationToken);

    public Task<DateTime> ReadExpiryCutoffAsync(CancellationToken cancellationToken) => ReadUtcNowAsync(readDb, cancellationToken);

    public async Task<List<OrderExpiryCandidate>> FindDueOrdersAsync(OrderExpiryCandidate? after, int limit,
        CancellationToken cancellationToken) =>
        await FindDueOrdersAsync(await ReadExpiryCutoffAsync(cancellationToken), after, limit, cancellationToken);

    public Task<List<OrderExpiryCandidate>> FindDueOrdersAsync(DateTime cutoffUtc, OrderExpiryCandidate? after, int limit,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var afterDeadline = after?.ExpiresAtUtc ?? DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);
        var afterId = after?.OrderId ?? Guid.Empty;
        return readDb.Database.SqlQuery<OrderExpiryCandidate>($"""
            SELECT id AS "OrderId", store_id AS "StoreId", expires_at AS "ExpiresAtUtc"
            FROM retailflow.orders
            WHERE status = 'pending' AND expires_at <= {cutoffUtc} AND (expires_at, id) > ({afterDeadline}, {afterId})
            ORDER BY expires_at, id
            LIMIT {limit}
            """).ToListAsync(cancellationToken);
    }

    public Task<OrderClosureOutcome> ExpireAsync(OrderExpiryCandidate candidate, CancellationToken cancellationToken) =>
        CloseAsync(null, candidate.StoreId, candidate.OrderId, Guid.NewGuid(), OrderStatus.Expired, cancellationToken);

    private Task<OrderClosureOutcome> CloseAsync(Guid? actorId, Guid storeId, Guid orderId, Guid correlationId,
        OrderStatus target, CancellationToken cancellationToken) => new OrderTransactionStrategy(readDb).ExecuteOrderAsync(async token =>
    {
        await using var db = new RetailFlowDbContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        await OrderTransactionStrategy.SetTimeoutsAsync(db, token);

        var expiring = target == OrderStatus.Expired;
        var lockQuery = expiring
            ? db.Orders.FromSqlInterpolated($"""
                SELECT * FROM retailflow.orders WHERE id = {orderId} AND store_id = {storeId} FOR NO KEY UPDATE SKIP LOCKED
                """)
            : db.Orders.FromSqlInterpolated($"""
                SELECT * FROM retailflow.orders WHERE id = {orderId} AND store_id = {storeId} FOR NO KEY UPDATE
                """);
        var orders = await lockQuery.ToListAsync(token);
        var order = orders.SingleOrDefault();
        if (order is null)
        {
            return OrderClosureOutcome.NotFound;
        }

        if (!expiring)
        {
            var stores = await db.Database.SqlQuery<bool>($"""
                SELECT is_active AS "Value" FROM retailflow.stores WHERE id = {storeId} FOR SHARE
                """).ToListAsync(token);
            if (!stores.SingleOrDefault())
            {
                return OrderClosureOutcome.StoreUnavailable;
            }
        }

        if (order.Status == target)
        {
            return target == OrderStatus.Confirmed ? OrderClosureOutcome.AlreadyConfirmed : OrderClosureOutcome.Closed;
        }

        if (order.Status != OrderStatus.Reserved)
        {
            return OrderClosureOutcome.InvalidState;
        }

        var items = order.Items.ToDictionary(item => item.ProductId);
        var productIds = items.Keys.ToArray();
        var balances = await db.Inventory.FromSqlInterpolated($"""
            SELECT * FROM retailflow.inventory
            WHERE store_id = {storeId} AND product_id = ANY ({productIds})
            ORDER BY product_id FOR NO KEY UPDATE
            """).ToListAsync(token);

        var ownReservations = await db.StockReservations
            .CountAsync(reservation => reservation.StoreId == storeId && reservation.OrderId == orderId, token);
        // All writers touching these reservations serialize on the balance locks.
        var heldQuantities = await db.StockReservations
            .Where(reservation => reservation.StoreId == storeId && productIds.Contains(reservation.ProductId) &&
                reservation.Order.Status == OrderStatus.Reserved)
            .GroupBy(reservation => reservation.ProductId)
            .Select(group => new { ProductId = group.Key, Quantity = group.Sum(reservation => (long)reservation.Item.Quantity) })
            .ToDictionaryAsync(row => row.ProductId, row => row.Quantity, token);

        var now = await ReadUtcNowAsync(db, token);
        if (expiring && now < order.ExpiresAtUtc)
        {
            return OrderClosureOutcome.NotDue;
        }

        if (!expiring && now >= order.ExpiresAtUtc)
        {
            return OrderClosureOutcome.DeadlineReached;
        }

        if (items.Count == 0 || ownReservations != items.Count || balances.Count != items.Count)
        {
            return OrderClosureOutcome.ReservationConflict;
        }

        if (balances.Any(balance => balance.Reserved < items[balance.ProductId].Quantity ||
            balance.OnHand < items[balance.ProductId].Quantity))
        {
            return OrderClosureOutcome.InsufficientStock;
        }

        if (now < order.CreatedAtUtc || balances.Any(balance => balance.UpdatedAtUtc > now ||
            balance.Reserved != heldQuantities.GetValueOrDefault(balance.ProductId)))
        {
            return OrderClosureOutcome.ReservationConflict;
        }

        var userId = actorId.GetValueOrDefault();
        InventoryMovementKind? movementKind;
        var changed = target switch
        {
            OrderStatus.Confirmed => order.Confirm(userId, now, out movementKind),
            OrderStatus.Cancelled => order.Cancel(userId, now, out movementKind),
            OrderStatus.Expired => order.Expire(now, out movementKind),
            _ => throw new ArgumentOutOfRangeException(nameof(target))
        };
        if (!changed || movementKind is not { } kind)
        {
            throw new InvalidOperationException("The order did not complete its selected transition.");
        }

        var eventId = Guid.NewGuid();
        var integrationEvent = target switch
        {
            OrderStatus.Confirmed => OrderIntegrationEvent.Create(eventId, new OrderConfirmed(orderId, storeId, userId, correlationId, now), eventJson),
            OrderStatus.Cancelled => OrderIntegrationEvent.Create(eventId, new OrderCancelled(orderId, storeId, userId, correlationId, now), eventJson),
            OrderStatus.Expired => OrderIntegrationEvent.Create(eventId, new OrderExpired(orderId, storeId, correlationId, now), eventJson),
            _ => throw new ArgumentOutOfRangeException(nameof(target))
        };
        db.OrderEvents.Add(OrderEvent.Record(order, correlationId, expiring ? ExpiryWorkerName : null));
        PostgresOutbox.StageOrder(db, integrationEvent, storeId);

        // The order's terminal status determines the state of each reservation link.
        foreach (var balance in balances)
        {
            var movement = balance.ApplyMovement(Guid.NewGuid(), kind, items[balance.ProductId].Quantity,
                null, correlationId, now, actorId, expiring ? ExpiryWorkerName : null, orderId, eventId);
            db.InventoryMovements.Add(movement);
        }

        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return OrderClosureOutcome.Closed;
    }, cancellationToken);

    private static Task<DateTime> ReadUtcNowAsync(RetailFlowDbContext db, CancellationToken cancellationToken) =>
        db.Database.SqlQueryRaw<DateTime>("SELECT clock_timestamp() AS \"Value\"").SingleAsync(cancellationToken);
}
