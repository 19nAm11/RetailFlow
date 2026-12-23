using System.Net;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using RetailFlow.Infrastructure.Persistence;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    public enum OrderWriteCheckpoint
    {
        FirstInventoryUpdate,
        OrderWrite,
        FirstMovement
    }

    [Theory]
    [InlineData(OrderStatus.Reserved, OrderWriteCheckpoint.FirstInventoryUpdate)]
    [InlineData(OrderStatus.Reserved, OrderWriteCheckpoint.OrderWrite)]
    [InlineData(OrderStatus.Reserved, OrderWriteCheckpoint.FirstMovement)]
    [InlineData(OrderStatus.Confirmed, OrderWriteCheckpoint.FirstInventoryUpdate)]
    [InlineData(OrderStatus.Confirmed, OrderWriteCheckpoint.OrderWrite)]
    [InlineData(OrderStatus.Confirmed, OrderWriteCheckpoint.FirstMovement)]
    [InlineData(OrderStatus.Cancelled, OrderWriteCheckpoint.FirstInventoryUpdate)]
    [InlineData(OrderStatus.Cancelled, OrderWriteCheckpoint.OrderWrite)]
    [InlineData(OrderStatus.Cancelled, OrderWriteCheckpoint.FirstMovement)]
    public Task IntermediateOrderWriteFailureRestoresAllCommittedState(OrderStatus target, OrderWriteCheckpoint checkpoint) =>
        RunAsync(async (db, api, ct) =>
        {
            const string key = "order-rollback-test";
            var (storeId, subject) = await SeedOrderCreationAsync(db, ct);
            var token = api.Token(subject);
            var creating = target == OrderStatus.Reserved;
            Guid orderId = default;
            Guid unrelatedId = default;
            if (!creating)
            {
                using var original = await SubmitOrderAsync(api, storeId, token, ct, key);
                Assert.Equal(HttpStatusCode.Created, original.StatusCode);
                orderId = await ReadOrderIdAsync(original, ct);
                using var unrelated = await SubmitOrderAsync(api, storeId, token, ct, key: "unrelated-hold", lastQuantity: 1);
                Assert.Equal(HttpStatusCode.Created, unrelated.StatusCode);
                unrelatedId = await ReadOrderIdAsync(unrelated, ct);
            }

            var baseline = await CaptureOrderWriteStateAsync(db, ct);
            await InstallOrderWriteFaultAsync(db, target, checkpoint, ct);
            using var failed = await SendAsync();
            await AssertOrderProblemAsync(failed, HttpStatusCode.InternalServerError, "internal-error", ct);
            Assert.DoesNotContain("Injected order write failure", await failed.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
            var hits = await db.Database.SqlQueryRaw<long>("""
                SELECT CASE WHEN is_called THEN last_value ELSE 0 END AS "Value" FROM order_rollback_test.checkpoint_hits
                """).SingleAsync(ct);
            Assert.Equal(1L, hits);
            Assert.Equal(baseline, await CaptureOrderWriteStateAsync(db, ct));
            await AssertStockInvariantsAsync(db, ct);
            if (!creating)
            {
                var active = await db.StockReservations.AsNoTracking().ToListAsync(ct);
                Assert.Equal(4, active.Count);
                Assert.All(active, reservation => Assert.Equal(StockReservationState.Active, reservation.State));
            }

            // The fault has fired once. The same request can now use the normal transaction.
            using var recovered = await SendAsync();
            Assert.Equal(creating ? HttpStatusCode.Created : HttpStatusCode.OK, recovered.StatusCode);
            if (creating)
            {
                await AssertSingleCommittedCartAsync(db, ct);
                orderId = await ReadOrderIdAsync(recovered, ct);
            }
            else
            {
                await AssertRecoveredClosureAsync(db, orderId, unrelatedId, target, ct);
            }

            await AssertStockInvariantsAsync(db, ct);
            var afterCommit = await CaptureOrderWriteStateAsync(db, ct);
            using var replay = await SendAsync();
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.Equal(orderId, await ReadOrderIdAsync(replay, ct));
            Assert.Equal(afterCommit, await CaptureOrderWriteStateAsync(db, ct));

            Task<HttpResponseMessage> SendAsync() => target switch
            {
                OrderStatus.Reserved => SubmitOrderAsync(api, storeId, token, ct, key, reverse: true),
                OrderStatus.Confirmed => api.SendAsync(HttpMethod.Post, ConfirmRoute(orderId), token, ct),
                OrderStatus.Cancelled => api.SendAsync(HttpMethod.Post, CancelRoute(orderId), token, ct),
                _ => throw new ArgumentOutOfRangeException(nameof(target))
            };
        });

    private static async Task InstallOrderWriteFaultAsync(RetailFlowDbContext db, OrderStatus target, OrderWriteCheckpoint checkpoint,
        CancellationToken ct)
    {
        await db.Database.ExecuteSqlRawAsync("""
            CREATE SCHEMA order_rollback_test;
            CREATE SEQUENCE order_rollback_test.checkpoint_hits;
            CREATE TABLE order_rollback_test.inventory_before AS
                SELECT store_id, product_id, on_hand, reserved FROM retailflow.inventory;

            CREATE FUNCTION order_rollback_test.abort_once() RETURNS trigger LANGUAGE plpgsql AS $fault$
            BEGIN
                IF TG_TABLE_NAME = 'inventory' THEN
                    IF (SELECT count(*) FROM retailflow.inventory AS current_balance
                        JOIN order_rollback_test.inventory_before AS baseline USING (store_id, product_id)
                        WHERE (current_balance.on_hand, current_balance.reserved) IS DISTINCT FROM (baseline.on_hand, baseline.reserved)) <> 1 THEN
                        RETURN NEW;
                    END IF;
                ELSIF TG_TABLE_NAME = 'inventory_movements' THEN
                    IF NOT EXISTS (SELECT 1 FROM retailflow.outbox_events WHERE event_id = NEW.event_id)
                        OR (SELECT count(*) FROM retailflow.inventory_movements WHERE event_id = NEW.event_id) <> 1 THEN
                        RETURN NEW;
                    END IF;
                END IF;

                IF nextval('order_rollback_test.checkpoint_hits') = 1 THEN
                    RAISE EXCEPTION 'Injected order write failure' USING ERRCODE = '23514';
                END IF;
                RETURN NEW;
            END;
            $fault$;
            """, ct);

        // AFTER triggers reach the checkpoint only after PostgreSQL has executed its row write.
        var trigger = (checkpoint, target) switch
        {
            (OrderWriteCheckpoint.FirstInventoryUpdate, _) => """
                CREATE TRIGGER trip_order_write AFTER UPDATE OF reserved ON retailflow.inventory
                FOR EACH ROW WHEN (OLD.reserved IS DISTINCT FROM NEW.reserved) EXECUTE FUNCTION order_rollback_test.abort_once();
                """,
            (OrderWriteCheckpoint.OrderWrite, OrderStatus.Reserved) => """
                CREATE TRIGGER trip_order_write AFTER INSERT ON retailflow.orders
                FOR EACH ROW WHEN (NEW.status = 'pending') EXECUTE FUNCTION order_rollback_test.abort_once();
                """,
            (OrderWriteCheckpoint.OrderWrite, _) => """
                CREATE TRIGGER trip_order_write AFTER UPDATE OF status ON retailflow.orders
                FOR EACH ROW WHEN (OLD.status IS DISTINCT FROM NEW.status) EXECUTE FUNCTION order_rollback_test.abort_once();
                """,
            (OrderWriteCheckpoint.FirstMovement, _) => """
                CREATE TRIGGER trip_order_write AFTER INSERT ON retailflow.inventory_movements
                FOR EACH ROW EXECUTE FUNCTION order_rollback_test.abort_once();
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(checkpoint))
        };
        await db.Database.ExecuteSqlRawAsync(trigger, ct);
    }

    // One committed snapshot covers values as well as row counts and identifiers.
    private static Task<string> CaptureOrderWriteStateAsync(RetailFlowDbContext db, CancellationToken ct) =>
        db.Database.SqlQueryRaw<string>("""
            SELECT jsonb_build_object(
                'inventory', (SELECT jsonb_agg(to_jsonb(b) ORDER BY store_id, product_id) FROM retailflow.inventory AS b),
                'orders', (SELECT jsonb_agg(to_jsonb(o) ORDER BY id) FROM retailflow.orders AS o),
                'order_events', (SELECT jsonb_agg(to_jsonb(h) ORDER BY order_id, sequence) FROM retailflow.order_events AS h),
                'items', (SELECT jsonb_agg(to_jsonb(i) ORDER BY order_id, product_id) FROM retailflow.order_items AS i),
                'reservations', (SELECT jsonb_agg(to_jsonb(r) ORDER BY order_id, product_id) FROM retailflow.stock_reservations AS r),
                'movements', (SELECT jsonb_agg(to_jsonb(m) ORDER BY id) FROM retailflow.inventory_movements AS m),
                'outbox', (SELECT jsonb_agg(to_jsonb(e) ORDER BY event_id) FROM retailflow.outbox_events AS e),
                'idempotency', (SELECT jsonb_agg(to_jsonb(k) ORDER BY actor_user_id, store_id, operation, idempotency_key)
                    FROM retailflow.idempotency_records AS k)
            )::text AS "Value"
            """).SingleAsync(ct);

    private static async Task AssertRecoveredClosureAsync(RetailFlowDbContext db, Guid orderId, Guid unrelatedId, OrderStatus target,
        CancellationToken ct)
    {
        var confirmed = target == OrderStatus.Confirmed;
        var statuses = await db.Orders.ToDictionaryAsync(row => row.Id, row => row.Status, ct);
        Assert.Equal(2, statuses.Count);
        Assert.Equal(target, statuses[orderId]);
        Assert.Equal(OrderStatus.Reserved, statuses[unrelatedId]);
        var balances = await ReadOrderInventoryAsync(db, ct);
        Assert.Equal(confirmed ? new[] { (8, 2), (7, 1) } : new[] { (10, 2), (10, 1) },
            balances.Select(row => (row.OnHand, row.Reserved)));
        var reservations = await db.StockReservations.AsNoTracking().ToListAsync(ct);
        Assert.Equal(4, reservations.Count);
        Assert.All(reservations, row => Assert.Equal(row.OrderId == unrelatedId ? StockReservationState.Active
            : confirmed ? StockReservationState.Consumed : StockReservationState.Released, row.State));

        var message = await db.OutboxEvents.SingleAsync(row => row.OrderId == orderId && row.EventType != OrderReserved.EventType, ct);
        Assert.Equal(confirmed ? OrderConfirmed.EventType : OrderCancelled.EventType, message.EventType);
        Assert.Equal(3, await db.OutboxEvents.CountAsync(ct));
        var kind = confirmed ? InventoryMovementKind.Confirm : InventoryMovementKind.Release;
        Assert.Equal(2, await db.InventoryMovements.CountAsync(row => row.OrderId == orderId && row.EventId == message.EventId && row.Kind == kind, ct));
        Assert.Equal(6, await db.InventoryMovements.CountAsync(ct));
        Assert.Equal(2, await db.IdempotencyRecords.CountAsync(ct));
    }
}
