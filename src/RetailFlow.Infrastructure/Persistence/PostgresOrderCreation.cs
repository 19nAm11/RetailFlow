using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RetailFlow.Application.Events;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Persistence.Entities;

namespace RetailFlow.Infrastructure.Persistence;

public sealed class PostgresOrderCreation(IdempotencyExecutor idempotency, IOptions<OperationalOptions> operations,
    IntegrationEventJsonContext? eventJson = null)
{
    /// <summary>Creates an order for an already authorized actor and store, or replays the committed order reference.</summary>
    public Task<IdempotencyResult> CreateAsync(Guid actorUserId, Guid storeId, string idempotencyKey,
        IEnumerable<(Guid ProductId, int Quantity)> lines, Guid correlationId, CancellationToken cancellationToken)
    {
        if (correlationId == Guid.Empty)
        {
            throw new ArgumentException("A correlation ID is required.", nameof(correlationId));
        }

        var cart = OrderCart.Normalize(lines);
        var hash = OrderCreationRequestHash.Compute(cart);
        var scope = new IdempotencyScope(actorUserId, storeId, OrderCreationRequestHash.Operation, idempotencyKey);
        return idempotency.ExecuteAsync(scope, hash, async (db, token) =>
        {
            var store = await db.Database.SqlQuery<bool>($"""
                SELECT is_active AS "Value" FROM retailflow.stores WHERE id = {storeId} FOR SHARE
                """).ToListAsync(token);
            if (!store.SingleOrDefault())
            {
                throw new OrderStoreUnavailableException();
            }

            // Pricing returns items in product ID order, so competing carts acquire inventory locks consistently.
            var items = await PostgresOrderPricing.SnapshotItemsAsync(db, cart, token);
            var balances = new InventoryBalance[items.Length];
            for (var index = 0; index < items.Length; index++)
            {
                var item = items[index];
                balances[index] = await PostgresInventoryReservation.TryReserveAsync(db, storeId, item.ProductId, item.Quantity, token)
                    ?? throw new OrderStockUnavailableException(item.ProductId);
            }

            var decisionTime = await db.Database.SqlQueryRaw<DateTime>("SELECT clock_timestamp() AS \"Value\"").SingleAsync(token);
            var latestBalanceUpdate = balances.Max(balance => balance.UpdatedAtUtc);
            var createdAt = decisionTime < latestBalanceUpdate ? latestBalanceUpdate : decisionTime;
            var order = new Order(Guid.NewGuid(), storeId, actorUserId, createdAt,
                createdAt.AddMinutes(operations.Value.ReservationLifetimeMinutes), items);
            var integrationEvent = OrderIntegrationEvent.Create(Guid.NewGuid(), createdAt,
                new OrderReserved(order.Id, storeId, actorUserId, correlationId, order.ExpiresAtUtc), eventJson);
            db.Orders.Add(order);
            db.OrderEvents.Add(OrderEvent.Record(order, correlationId));
            PostgresOutbox.StageOrder(db, integrationEvent, storeId);
            for (var index = 0; index < items.Length; index++)
            {
                var balance = balances[index];
                var quantity = items[index].Quantity;
                db.StockReservations.Add(new StockReservation(order, balance));

                // Reconstruct the audit snapshot from the locked update result. Only the movement is persisted here.
                var before = new InventoryBalance(storeId, balance.ProductId, createdAt, balance.OnHand,
                    balance.Reserved - quantity, balance.ReorderThreshold);
                db.InventoryMovements.Add(before.ApplyMovement(Guid.NewGuid(), InventoryMovementKind.Reserve, quantity,
                    null, correlationId, createdAt, actorUserId, orderId: order.Id, eventId: integrationEvent.EventId));
            }

            return new IdempotencyResponse((int)HttpStatusCode.Created, OrderId: order.Id);
        }, cancellationToken);
    }
}
