using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RetailFlow.Application.Access;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using RetailFlow.Infrastructure.Persistence;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Theory]
    [InlineData(OrderStatus.Confirmed)]
    [InlineData(OrderStatus.Cancelled)]
    [InlineData(OrderStatus.Expired)]
    public Task StockAuditReconcilesEveryChangeIncludingFailuresAndReplays(OrderStatus terminal) =>
        RunAsync(async (db, api, ct) =>
        {
            var (storeId, subject) = await SeedOrderCreationAsync(db, ct, onHand: 0);
            var manager = User("stock-manager");
            db.AddRange(manager, Membership(manager, await db.Stores.SingleAsync(ct), StoreRoles.Manager));
            await db.SaveChangesAsync(ct);
            var stock = new StockAudit(db, storeId, 0, ct);
            var managerToken = api.Token(manager.IdentitySubject);
            var staffToken = api.Token(subject);
            var staffId = SeedId.User(Issuer, subject);

            await AdjustAsync(OrderFirstProduct, 4, "Delivery");
            await AdjustAsync(OrderFirstProduct, 1, "COUNT_GAIN", correction: true);
            await AdjustAsync(OrderLastProduct, 2, "Delivery");

            // The first line fits, but the second line is short. Neither may retain a hold.
            await RejectAsync(() => SubmitOrderAsync(api, storeId, staffToken, ct, "cart"), HttpStatusCode.Conflict, "insufficient-stock");
            await AdjustAsync(OrderLastProduct, 1, "Delivery");
            using var created = await SubmitOrderAsync(api, storeId, staffToken, ct, "cart");
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var orderId = await ReadOrderIdAsync(created, ct);
            await stock.OrderAsync(orderId, OrderStatus.Reserved, ReadCorrelation(created), staffId);

            var threshold = $"{InventoryDetailPath(storeId, OrderFirstProduct)}/reorder-threshold";
            using var configured = await api.SendAsync(HttpMethod.Patch, threshold, managerToken, ct, new { reorderThreshold = 4 });
            Assert.Equal(HttpStatusCode.NoContent, configured.StatusCode);
            Assert.Equal(4, await db.Inventory.Where(row => row.ProductId == OrderFirstProduct).Select(row => row.ReorderThreshold).SingleAsync(ct));
            await stock.CheckAsync();

            await RejectAsync(() => CorrectAsync(0), HttpStatusCode.BadRequest, "validation-failed");
            await RejectAsync(() => CorrectAsync(-4), HttpStatusCode.Conflict, "insufficient-stock");
            await RejectMovementCommitAsync(db, ct);
            await RejectAsync(() => CorrectAsync(-3), HttpStatusCode.InternalServerError, "internal-error");
            await AllowMovementCommitAsync(db, ct);
            await AdjustAsync(OrderFirstProduct, -3, "COUNT_LOSS", correction: true);
            await RejectAsync(() => CorrectAsync(-1), HttpStatusCode.Conflict, "insufficient-stock");

            if (terminal == OrderStatus.Expired)
            {
                await ExpireAfterRollbackAsync(db, orderId, stock, ct);
            }
            else
            {
                var route = terminal == OrderStatus.Confirmed ? ConfirmRoute(orderId) : CancelRoute(orderId);
                using var closed = await api.SendAsync(HttpMethod.Post, route, managerToken, ct);
                Assert.Equal(HttpStatusCode.OK, closed.StatusCode);
                await stock.OrderAsync(orderId, terminal, ReadCorrelation(closed), manager.Id);
                var committed = await CaptureOrderWriteStateAsync(db, ct);
                using var replay = await api.SendAsync(HttpMethod.Post, route, managerToken, ct);
                Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
                Assert.Equal(committed, await CaptureOrderWriteStateAsync(db, ct));
            }

            var final = await CaptureOrderWriteStateAsync(db, ct);
            using var repeated = await SubmitOrderAsync(api, storeId, staffToken, ct, "cart", reverse: true);
            Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
            Assert.Equal(orderId, await ReadOrderIdAsync(repeated, ct));
            Assert.Equal(final, await CaptureOrderWriteStateAsync(db, ct));
            Assert.Equal(terminal, await db.Orders.Select(row => row.Status).SingleAsync(ct));
            await stock.CheckAsync();

            Task<HttpResponseMessage> CorrectAsync(int delta) => api.SendAsync(HttpMethod.Post, AdjustmentsRoute, managerToken, ct,
                new CorrectionInput(storeId, OrderFirstProduct, "correction", delta, "COUNT_LOSS"));

            async Task AdjustAsync(Guid productId, int delta, string reason, bool correction = false)
            {
                object body = correction
                    ? new CorrectionInput(storeId, productId, "correction", delta, reason)
                    : new { storeId, productId, kind = "receipt", quantityDelta = delta, reason };
                using var response = await api.SendAsync(HttpMethod.Post, AdjustmentsRoute, managerToken, ct, body);
                var json = await HttpContract.SuccessAsync(response, HttpStatusCode.Created, ct);
                await stock.AdjustmentAsync(productId, correction ? InventoryMovementKind.Correction : InventoryMovementKind.Receipt,
                    delta, reason, manager.Id, ReadCorrelation(response), json.GetProperty("id").GetGuid());
            }

            async Task RejectAsync(Func<Task<HttpResponseMessage>> request, HttpStatusCode expected, string code)
            {
                var before = await CaptureOrderWriteStateAsync(db, ct);
                using var response = await request();
                await HttpContract.ProblemAsync(response, expected, ct, code);
                Assert.Equal(before, await CaptureOrderWriteStateAsync(db, ct));
                await stock.CheckAsync();
            }
        });

    private static async Task ExpireAfterRollbackAsync(RetailFlowDbContext db, Guid orderId, StockAudit stock, CancellationToken ct)
    {
        var deadline = await db.Orders.Select(order => order.ExpiresAtUtc).SingleAsync(ct);
        var options = new DbContextOptionsBuilder<RetailFlowDbContext>();
        options.UseRetailFlowPostgres(db.Database.GetConnectionString()!);
        options.AddInterceptors(new DatabaseClock { UtcNow = deadline });
        await using var worker = new RetailFlowDbContext(options.Options);
        var expiry = new PostgresOrderClosure(worker, options.Options);
        var candidate = Assert.Single(await expiry.FindDueOrdersAsync(null, 10, ct));
        Assert.Equal(orderId, candidate.OrderId);

        // Sequence increments survive rollback and make the second inserted release fail only once.
        await db.Database.ExecuteSqlRawAsync("""
            CREATE SEQUENCE retailflow.release_attempts;
            CREATE FUNCTION retailflow.reject_second_release() RETURNS trigger LANGUAGE plpgsql AS $fault$
            BEGIN
                IF nextval('retailflow.release_attempts') = 2 THEN
                    RAISE EXCEPTION 'Injected second release failure' USING ERRCODE = '23514';
                END IF;
                RETURN NEW;
            END;
            $fault$;
            CREATE TRIGGER reject_second_release AFTER INSERT ON retailflow.inventory_movements
                FOR EACH ROW WHEN (NEW.kind = 'release') EXECUTE FUNCTION retailflow.reject_second_release();
            """, ct);
        var before = await CaptureOrderWriteStateAsync(db, ct);
        var failure = await Assert.ThrowsAsync<DbUpdateException>(() => expiry.ExpireAsync(candidate, ct));
        Assert.Equal(PostgresErrorCodes.CheckViolation, Assert.IsType<PostgresException>(failure.InnerException).SqlState);
        Assert.Equal(2L, await db.Database.SqlQueryRaw<long>("""
            SELECT last_value AS "Value" FROM retailflow.release_attempts
            """).SingleAsync(ct));
        Assert.Equal(before, await CaptureOrderWriteStateAsync(db, ct));
        await stock.CheckAsync();

        Assert.Equal(OrderClosureOutcome.Closed, await expiry.ExpireAsync(candidate, ct));
        var correlation = await db.OrderEvents.Where(row => row.EventType == OrderExpired.EventType)
            .Select(row => row.CorrelationId).SingleAsync(ct);
        await stock.OrderAsync(orderId, OrderStatus.Expired, Assert.IsType<Guid>(correlation), null);
        var after = await CaptureOrderWriteStateAsync(db, ct);
        Assert.Equal(OrderClosureOutcome.Closed, await expiry.ExpireAsync(candidate, ct));
        Assert.Equal(after, await CaptureOrderWriteStateAsync(db, ct));
    }

    [Fact]
    public Task StockAuditConcurrentCorrectionsCannotConsumeReservedUnits()
    {
        const int requests = 8;
        var probe = new InventoryWriteProbe(InventoryWriteProbe.LockBalance, requests);
        return RunAsync(async (db, api, ct) =>
        {
            var (storeId, subject) = await SeedOrderCreationAsync(db, ct, onHand: 5);
            var manager = User("stock-manager");
            db.AddRange(manager, Membership(manager, await db.Stores.SingleAsync(ct), StoreRoles.Manager));
            await db.SaveChangesAsync(ct);
            var stock = new StockAudit(db, storeId, 5, ct);
            using var order = await SubmitOrderAsync(api, storeId, api.Token(subject), ct, "held");
            Assert.Equal(HttpStatusCode.Created, order.StatusCode);
            await stock.OrderAsync(await ReadOrderIdAsync(order, ct), OrderStatus.Reserved, ReadCorrelation(order), SeedId.User(Issuer, subject));

            var token = api.Token(manager.IdentitySubject);
            var input = new CorrectionInput(storeId, OrderFirstProduct, "correction", -1, "COUNT_LOSS");
            var results = await Task.WhenAll(Enumerable.Range(0, requests).Select(async _ =>
            {
                using var response = await api.SendAsync(HttpMethod.Post, AdjustmentsRoute, token, ct, input);
                if (response.StatusCode == HttpStatusCode.Conflict)
                {
                    await HttpContract.ProblemAsync(response, HttpStatusCode.Conflict, ct, "insufficient-stock");
                    return (Correlation: ReadCorrelation(response), Movement: (Guid?)null);
                }
                var json = await HttpContract.SuccessAsync(response, HttpStatusCode.Created, ct);
                return (Correlation: ReadCorrelation(response), Movement: (Guid?)json.GetProperty("id").GetGuid());
            }));

            Assert.Equal(requests, probe.Attempts);
            Assert.Equal(requests, results.Select(row => row.Correlation).Distinct().Count());
            var winners = results.Where(row => row.Movement.HasValue).ToDictionary(row => row.Correlation);
            Assert.Equal(3, winners.Count);
            // Each successful operation removes one unit. Snapshots establish the order even if timestamps tie.
            var changes = await db.InventoryMovements.AsNoTracking().Where(row => row.Kind == InventoryMovementKind.Correction)
                .OrderByDescending(row => row.OnHandBefore).ToArrayAsync(ct);
            Assert.Equal(3, changes.Length);
            foreach (var change in changes)
            {
                Assert.True(winners.Remove(change.CorrelationId, out var result));
                Assert.Equal(result.Movement, change.Id);
                stock.Expect(OrderFirstProduct, InventoryMovementKind.Correction, -1, 0, manager.Id,
                    change.CorrelationId, "inventory.adjusted", reason: "COUNT_LOSS", movementId: change.Id);
            }
            Assert.Empty(winners);
            await stock.CheckAsync();
        }, probe);
    }

    // Expected quantities come from the fixture and commands, independent of the production balance methods.
    private sealed class StockAudit(RetailFlowDbContext db, Guid storeId, int initial, CancellationToken ct)
    {
        private readonly Dictionary<Guid, (int OnHand, int Reserved)> balances = new()
        {
            [OrderFirstProduct] = (initial, 0),
            [OrderLastProduct] = (initial, 0)
        };

        private readonly List<ExpectedMovement> expected = [];

        private sealed record ExpectedMovement(Guid Product, InventoryMovementKind Kind, (int, int) Before, (int, int) After,
            Guid? Actor, Guid Correlation, string EventType, Guid? Order, string? Reason, Guid? Movement);

        public void Expect(Guid product, InventoryMovementKind kind, int physicalDelta, int heldDelta,
            Guid? actor, Guid correlation, string eventType, Guid? order = null, string? reason = null, Guid? movementId = null)
        {
            var before = balances[product];
            var after = (before.OnHand + physicalDelta, before.Reserved + heldDelta);
            balances[product] = after;
            expected.Add(new(product, kind, before, after, actor, correlation, eventType, order, reason, movementId));
        }

        public Task AdjustmentAsync(Guid product, InventoryMovementKind kind, int delta, string reason,
            Guid actor, Guid correlation, Guid movement)
        {
            Expect(product, kind, delta, 0, actor, correlation, "inventory.adjusted", reason: reason, movementId: movement);
            return CheckAsync();
        }

        public Task OrderAsync(Guid order, OrderStatus status, Guid correlation, Guid? actor)
        {
            foreach (var (product, units) in new[] { (OrderFirstProduct, 2), (OrderLastProduct, 3) })
            {
                var (kind, physical, held, type) = status switch
                {
                    OrderStatus.Reserved => (InventoryMovementKind.Reserve, 0, units, "order.reserved"),
                    OrderStatus.Confirmed => (InventoryMovementKind.Confirm, -units, -units, "order.confirmed"),
                    OrderStatus.Cancelled => (InventoryMovementKind.Release, 0, -units, "order.cancelled"),
                    OrderStatus.Expired => (InventoryMovementKind.Release, 0, -units, "order.expired"),
                    _ => throw new ArgumentOutOfRangeException(nameof(status))
                };
                Expect(product, kind, physical, held, actor, correlation, type, order);
            }
            return CheckAsync();
        }

        public async Task CheckAsync()
        {
            await AssertStockInvariantsAsync(db, ct);
            var saved = await db.Inventory.AsNoTracking().ToDictionaryAsync(row => row.ProductId, ct);
            Assert.Equal(balances.Count, saved.Count);
            foreach (var (product, quantities) in balances)
            {
                var row = saved[product];
                Assert.Equal(storeId, row.StoreId);
                Assert.Equal(quantities, (row.OnHand, row.Reserved));
            }

            var movements = await db.InventoryMovements.AsNoTracking().ToDictionaryAsync(row => (row.CorrelationId, row.ProductId), ct);
            var events = await db.OutboxEvents.AsNoTracking().ToDictionaryAsync(row => row.EventId, ct);
            Assert.Equal(expected.Count, movements.Count);
            Assert.Equal(expected.Select(row => row.Correlation).Distinct().Count(), events.Count);
            foreach (var change in expected)
            {
                var movement = movements[(change.Correlation, change.Product)];
                Assert.NotEqual(Guid.Empty, movement.Id);
                Assert.NotEqual(Guid.Empty, movement.CorrelationId);
                if (change.Movement.HasValue)
                {
                    Assert.Equal(change.Movement, movement.Id);
                }
                Assert.Equal(storeId, movement.StoreId);
                Assert.Equal(change.Kind, movement.Kind);
                Assert.Equal(change.Before, (movement.OnHandBefore, movement.ReservedBefore));
                Assert.Equal(change.After, (movement.OnHandAfter, movement.ReservedAfter));
                Assert.Equal(change.Order, movement.OrderId);
                Assert.Equal(change.Actor, movement.ActorUserId);
                Assert.Equal(change.Actor is null ? "order-expiry" : null, movement.WorkerName);
                Assert.Equal(change.Reason, movement.Reason);
                var envelope = events[Assert.IsType<Guid>(movement.EventId)];
                Assert.Equal((storeId, change.Order, change.EventType), (envelope.StoreId, envelope.OrderId, envelope.EventType));
                Assert.Equal(DateTimeKind.Utc, movement.OccurredAtUtc.Kind);
                Assert.Equal(envelope.CreatedAtUtc, movement.OccurredAtUtc);
                using var payload = JsonDocument.Parse(envelope.Payload);
                Assert.Equal(change.Correlation, payload.RootElement.GetProperty("correlationId").GetGuid());
            }
        }
    }

    // For fixtures with no unlinked opening holds, the database must agree with all pending order lines.
    private static async Task AssertStockInvariantsAsync(RetailFlowDbContext db, CancellationToken ct)
    {
        var violations = await db.Database.SqlQueryRaw<string>("""
            WITH held AS (
                SELECT r.store_id, r.product_id, sum(i.quantity) AS units
                FROM retailflow.stock_reservations r
                JOIN retailflow.orders o ON o.id = r.order_id AND o.store_id = r.store_id
                JOIN retailflow.order_items i ON i.order_id = r.order_id AND i.store_id = r.store_id AND i.product_id = r.product_id
                WHERE o.status = 'pending'
                GROUP BY r.store_id, r.product_id
            )
            SELECT 'balance ' || b.store_id || '/' || b.product_id AS "Value"
            FROM retailflow.inventory b LEFT JOIN held USING (store_id, product_id)
            WHERE b.on_hand < 0 OR b.reserved < 0 OR b.reserved > b.on_hand
               OR b.reserved <> coalesce(held.units, 0)
            UNION ALL
            SELECT 'missing reservation ' || i.order_id || '/' || i.product_id
            FROM retailflow.order_items i LEFT JOIN retailflow.stock_reservations r USING (order_id, store_id, product_id)
            WHERE r.order_id IS NULL
            UNION ALL
            SELECT 'movement ' || id
            FROM retailflow.inventory_movements
            WHERE on_hand_before < 0 OR reserved_before < 0 OR reserved_before > on_hand_before
               OR on_hand_after < 0 OR reserved_after < 0 OR reserved_after > on_hand_after
            """).ToListAsync(ct);
        Assert.Empty(violations);
    }
}
