using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Application.Access;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using RetailFlow.Infrastructure.Persistence;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Fact]
    public Task OrderCancellationReleasesOnlyThatOrdersStockAndReplaysOnce() => RunAsync(async (db, api, ct) =>
    {
        var (orderId, storeId, token) = await SeedReservedOrderAsync(db, api, ct);
        using var otherCart = await SubmitOrderAsync(api, storeId, token, ct, key: "other-active-cancel-order", lastQuantity: 1);
        Assert.Equal(HttpStatusCode.Created, otherCart.StatusCode);
        var otherOrderId = await ReadOrderIdAsync(otherCart, ct);

        var path = CancelRoute(orderId);
        using var response = await api.SendAsync(HttpMethod.Post, path, token, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync(ct);
        using var body = JsonDocument.Parse(json);
        Assert.Equal("cancelled", body.RootElement.GetProperty("status").GetString());
        var closedAt = body.RootElement.GetProperty("closedAt").GetDateTime();

        using var replay = await api.SendAsync(HttpMethod.Post, path, token, ct);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(json, await replay.Content.ReadAsStringAsync(ct));

        var saved = await db.Orders.AsNoTracking().SingleAsync(row => row.Id == orderId, ct);
        Assert.Equal((OrderStatus.Cancelled, closedAt, saved.CreatedByUserId), (saved.Status, saved.ClosedAtUtc, saved.ClosedByUserId));
        Assert.True(closedAt < saved.ExpiresAtUtc);
        var balances = await db.Inventory.AsNoTracking().OrderBy(row => row.ProductId).ToArrayAsync(ct);
        Assert.Equal(new[] { (10, 2, 8), (10, 1, 9) }, balances.Select(row => (row.OnHand, row.Reserved, row.Available)));

        var reservations = await db.StockReservations.AsNoTracking().ToArrayAsync(ct);
        Assert.Equal(4, reservations.Length);
        Assert.All(reservations.Where(row => row.OrderId == orderId),
            row => Assert.Equal((StockReservationState.Released, closedAt), (row.State, row.ClosedAtUtc)));
        Assert.All(reservations.Where(row => row.OrderId == otherOrderId),
            row => Assert.Equal(StockReservationState.Active, row.State));

        var message = await db.OutboxEvents.AsNoTracking().SingleAsync(row => row.EventType == OrderCancelled.EventType, ct);
        var correlationId = Guid.Parse(Assert.Single(response.Headers.GetValues("X-Correlation-ID")));
        Assert.Equal((orderId, storeId, closedAt), (message.OrderId, message.StoreId, message.CreatedAtUtc));
        Assert.Equal(new OrderCancelled(orderId, storeId, saved.CreatedByUserId, correlationId, closedAt),
            JsonSerializer.Deserialize<OrderCancelled>(message.Payload, JsonSerializerOptions.Web));
        var movements = await db.InventoryMovements.AsNoTracking().Where(row => row.EventId == message.EventId)
            .OrderBy(row => row.ProductId).ToArrayAsync(ct);
        Assert.Equal(new[] { (10, 10, 4, 2), (10, 10, 4, 1) },
            movements.Select(row => (row.OnHandBefore, row.OnHandAfter, row.ReservedBefore, row.ReservedAfter)));
        Assert.All(movements, row =>
            Assert.Equal((InventoryMovementKind.Release, orderId, correlationId, closedAt),
                (row.Kind, row.OrderId, row.CorrelationId, row.OccurredAtUtc)));
    });

    [Fact]
    public Task OrderCancellationRejectsAConfirmedOrder() => RunAsync(async (db, api, ct) =>
    {
        var (orderId, _, token) = await SeedReservedOrderAsync(db, api, ct);
        using var confirmed = await api.SendAsync(HttpMethod.Post, ConfirmRoute(orderId), token, ct);
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);

        var before = await ReadOrderInventoryAsync(db, ct);
        using var response = await api.SendAsync(HttpMethod.Post, CancelRoute(orderId), token, ct);
        await AssertOrderProblemAsync(response, HttpStatusCode.Conflict, "order-state-conflict", ct);
        await AssertNoCancellationAsync(db, orderId, before, OrderStatus.Confirmed, ct);
    });

    [Theory]
    [InlineData(OrderStatus.Reserved, "order-expiry-reached")]
    [InlineData(OrderStatus.Expired, "order-state-conflict")]
    public Task OrderCancellationRejectsOrdersPastTheirDeadline(OrderStatus status, string errorCode) =>
        RunAsync(async (db, api, ct) =>
        {
            var (storeId, subject) = await SeedOrderCreationAsync(db, ct);
            var actor = await db.UserAccounts.SingleAsync(row => row.IdentitySubject == subject, ct);
            var order = new Order(Guid.NewGuid(), storeId, actor.Id, CreatedAt, CreatedAt.AddMinutes(15),
                [new OrderItem(OrderFirstProduct, 2, 2.25m)]);
            var balance = await db.Inventory.SingleAsync(row => row.ProductId == OrderFirstProduct, ct);
            balance.SetQuantities(balance.OnHand, 2, CreatedAt);
            db.AddRange(order, new StockReservation(order, balance));
            await db.SaveChangesAsync(ct);
            if (status == OrderStatus.Expired)
            {
                order.Expire(order.ExpiresAtUtc);
                balance.SetQuantities(balance.OnHand, 0, order.ExpiresAtUtc);
                await db.SaveChangesAsync(ct);
            }

            var before = await ReadOrderInventoryAsync(db, ct);
            using var response = await api.SendAsync(HttpMethod.Post, CancelRoute(order.Id), api.Token(subject), ct);
            await AssertOrderProblemAsync(response, HttpStatusCode.Conflict, errorCode, ct);
            await AssertNoCancellationAsync(db, order.Id, before, status, ct);
        });

    [Fact]
    public Task ConcurrentOrderCancellationsHaveOneTerminalEffect() => RunAsync(async (db, api, ct) =>
    {
        var (orderId, _, token) = await SeedReservedOrderAsync(db, api, ct);
        var path = CancelRoute(orderId);
        var responses = await SendCompetingOrderActionsAsync(db, api, orderId, token, path, path, ct);
        using var first = responses[0];
        using var second = responses[1];
        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        Assert.Equal(await first.Content.ReadAsStringAsync(ct), await second.Content.ReadAsStringAsync(ct));

        var saved = await db.Orders.AsNoTracking().SingleAsync(row => row.Id == orderId, ct);
        Assert.Equal(OrderStatus.Cancelled, saved.Status);
        var message = await db.OutboxEvents.AsNoTracking().SingleAsync(row => row.OrderId == orderId &&
            row.EventType == OrderCancelled.EventType, ct);
        Assert.Equal(2, await db.InventoryMovements.CountAsync(row => row.EventId == message.EventId, ct));
        var balances = await db.Inventory.AsNoTracking().OrderBy(row => row.ProductId).ToArrayAsync(ct);
        Assert.Equal(new[] { (10, 0), (10, 0) }, balances.Select(row => (row.OnHand, row.Reserved)));
    });

    [Fact]
    public Task OrderCancellationRollsBackIfCommitFails() => RunAsync(async (db, api, ct) =>
    {
        var (orderId, _, token) = await SeedReservedOrderAsync(db, api, ct);
        var before = await ReadOrderInventoryAsync(db, ct);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION retailflow.fail_test_cancellation() RETURNS trigger
            LANGUAGE plpgsql AS $test$
            BEGIN
                IF EXISTS (SELECT 1 FROM retailflow.orders WHERE id = NEW.order_id AND status = 'cancelled')
                    AND (SELECT count(*) FROM retailflow.inventory_movements WHERE event_id = NEW.event_id AND kind = 'release') = 2
                    AND (SELECT sum(on_hand) FROM retailflow.inventory WHERE store_id = NEW.store_id) = 20
                    AND (SELECT sum(reserved) FROM retailflow.inventory WHERE store_id = NEW.store_id) = 0 THEN
                    RAISE EXCEPTION 'Injected deferred cancellation failure' USING ERRCODE = '23514';
                END IF;
                RETURN NEW;
            END;
            $test$;
            CREATE CONSTRAINT TRIGGER tr_fail_test_cancellation
                AFTER INSERT ON retailflow.outbox_events DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW WHEN (NEW.event_type = 'order.cancelled') EXECUTE FUNCTION retailflow.fail_test_cancellation();
            """, ct);

        var path = CancelRoute(orderId);
        using var failed = await api.SendAsync(HttpMethod.Post, path, token, ct);
        await AssertOrderProblemAsync(failed, HttpStatusCode.InternalServerError, "internal-error", ct);
        await AssertNoCancellationAsync(db, orderId, before, OrderStatus.Reserved, ct);
        var reservations = await db.StockReservations.AsNoTracking().Where(row => row.OrderId == orderId).ToArrayAsync(ct);
        Assert.Equal(2, reservations.Length);
        Assert.All(reservations, row => Assert.Equal(StockReservationState.Active, row.State));

        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER tr_fail_test_cancellation ON retailflow.outbox_events", ct);
        using var recovered = await api.SendAsync(HttpMethod.Post, path, token, ct);
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
    });

    [Fact]
    public Task OrderCancellationRequiresWriteAccessToTheOwningStore() => RunAsync(async (db, api, ct) =>
    {
        var (orderId, storeId, _) = await SeedReservedOrderAsync(db, api, ct);
        var store = await db.Stores.SingleAsync(row => row.Id == storeId, ct);
        var viewer = User("cancellation-viewer");
        var outsider = User("cancellation-outsider");
        db.AddRange(viewer, outsider, Membership(viewer, store, StoreRoles.Viewer));
        await db.SaveChangesAsync(ct);

        var path = CancelRoute(orderId);
        var before = await ReadOrderInventoryAsync(db, ct);
        using var anonymous = await api.SendAsync(HttpMethod.Post, path, null, ct);
        await AssertContractProblemAsync(anonymous, HttpStatusCode.Unauthorized, ct);
        using var hidden = await api.SendAsync(HttpMethod.Post, path, api.Token(outsider.IdentitySubject), ct);
        await AssertContractProblemAsync(hidden, HttpStatusCode.NotFound, ct);
        using var denied = await api.SendAsync(HttpMethod.Post, path, api.Token(viewer.IdentitySubject), ct);
        await AssertContractProblemAsync(denied, HttpStatusCode.Forbidden, ct);
        await AssertNoCancellationAsync(db, orderId, before, OrderStatus.Reserved, ct);
    });

    private static string CancelRoute(Guid orderId) => $"{OrdersRoute}/{orderId:D}/cancel";

    private static async Task AssertNoCancellationAsync(RetailFlowDbContext db, Guid id, List<OrderInventoryState> before,
        OrderStatus expected, CancellationToken ct)
    {
        Assert.Equal(before, await ReadOrderInventoryAsync(db, ct));
        Assert.Equal(expected, await db.Orders.Where(row => row.Id == id).Select(row => row.Status).SingleAsync(ct));
        Assert.False(await db.InventoryMovements.AnyAsync(row => row.OrderId == id && row.Kind == InventoryMovementKind.Release &&
            row.ActorUserId != null, ct));
        Assert.False(await db.OutboxEvents.AnyAsync(row => row.OrderId == id && row.EventType == OrderCancelled.EventType, ct));
    }
}
