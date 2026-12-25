using System.Data;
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
    [Fact]
    public Task OrderConfirmationConsumesOnlyThatOrdersStockAndReplaysOnce() => RunAsync(async (db, api, ct) =>
    {
        var (orderId, storeId, token) = await SeedReservedOrderAsync(db, api, ct);
        using var otherCart = await SubmitOrderAsync(api, storeId, token, ct, key: "other-active-order", lastQuantity: 1);
        Assert.Equal(HttpStatusCode.Created, otherCart.StatusCode);
        var otherOrderId = await ReadOrderIdAsync(otherCart, ct);

        using var metrics = new MessagingMetricProbe();
        var path = ConfirmRoute(orderId);
        using var response = await api.SendAsync(HttpMethod.Post, path, token, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        Assert.Equal("confirmed", body.RootElement.GetProperty("status").GetString());
        var closedAt = body.RootElement.GetProperty("closedAt").GetDateTime();

        using var replay = await api.SendAsync(HttpMethod.Post, path, token, ct);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(1d, metrics.Sum("retailflow.order.confirmations", ("outcome", "confirmed")));
        Assert.Equal(1d, metrics.Sum("retailflow.order.confirmations", ("outcome", "replayed")));
        Assert.Equal(await response.Content.ReadAsStringAsync(ct), await replay.Content.ReadAsStringAsync(ct));

        var saved = await db.Orders.AsNoTracking().SingleAsync(order => order.Id == orderId, ct);
        Assert.Equal((OrderStatus.Confirmed, closedAt, saved.CreatedByUserId), (saved.Status, saved.ClosedAtUtc, saved.ClosedByUserId));
        Assert.True(closedAt < saved.ExpiresAtUtc);
        var balances = await db.Inventory.AsNoTracking().OrderBy(balance => balance.ProductId).ToArrayAsync(ct);
        Assert.Equal(new[] { (8, 2, 6), (7, 1, 6) }, balances.Select(balance => (balance.OnHand, balance.Reserved, balance.Available)));

        var reservations = await db.StockReservations.AsNoTracking().ToArrayAsync(ct);
        Assert.Equal(4, reservations.Length);
        Assert.All(reservations.Where(reservation => reservation.OrderId == orderId),
            reservation => Assert.Equal((StockReservationState.Consumed, closedAt), (reservation.State, reservation.ClosedAtUtc)));
        Assert.All(reservations.Where(reservation => reservation.OrderId == otherOrderId),
            reservation => Assert.Equal(StockReservationState.Active, reservation.State));

        var message = await db.OutboxEvents.AsNoTracking().SingleAsync(row => row.EventType == OrderConfirmed.EventType, ct);
        var correlationId = Guid.Parse(Assert.Single(response.Headers.GetValues("X-Correlation-ID")));
        Assert.Equal((orderId, storeId, closedAt), (message.OrderId, message.StoreId, message.CreatedAtUtc));
        Assert.Equal(new OrderConfirmed(orderId, storeId, saved.CreatedByUserId, correlationId, closedAt),
            JsonSerializer.Deserialize<OrderConfirmed>(message.Payload, JsonSerializerOptions.Web));
        var movements = await db.InventoryMovements.AsNoTracking().Where(row => row.EventId == message.EventId)
            .OrderBy(row => row.ProductId).ToArrayAsync(ct);
        Assert.Equal(new[] { (10, 8, 4, 2), (10, 7, 4, 1) },
            movements.Select(row => (row.OnHandBefore, row.OnHandAfter, row.ReservedBefore, row.ReservedAfter)));
        Assert.All(movements, row =>
            Assert.Equal((InventoryMovementKind.Confirm, orderId, correlationId, closedAt),
                (row.Kind, row.OrderId, row.CorrelationId, row.OccurredAtUtc)));
    });

    [Fact]
    public Task ConcurrentOrderConfirmationsConsumeStockOnce() => RunAsync(async (db, api, ct) =>
    {
        var (orderId, _, token) = await SeedReservedOrderAsync(db, api, ct);
        var path = ConfirmRoute(orderId);
        using var metrics = new MessagingMetricProbe();
        var responses = await SendCompetingOrderActionsAsync(db, api, orderId, token, path, path, ct);
        Assert.Equal(1d, metrics.Sum("retailflow.order.confirmations", ("outcome", "confirmed")));
        Assert.Equal(1d, metrics.Sum("retailflow.order.confirmations", ("outcome", "replayed")));
        using var first = responses[0];
        using var second = responses[1];
        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        Assert.Equal(await first.Content.ReadAsStringAsync(ct), await second.Content.ReadAsStringAsync(ct));
        var message = await db.OutboxEvents.AsNoTracking().SingleAsync(row => row.EventType == OrderConfirmed.EventType, ct);
        Assert.Equal(2, await db.InventoryMovements.CountAsync(row => row.EventId == message.EventId, ct));
        var balances = await db.Inventory.AsNoTracking().OrderBy(row => row.ProductId).ToArrayAsync(ct);
        Assert.Equal(new[] { (8, 0), (7, 0) }, balances.Select(row => (row.OnHand, row.Reserved)));
    });

    private static async Task<HttpResponseMessage[]> SendCompetingOrderActionsAsync(RetailFlowDbContext db, PolicyApi api,
        Guid orderId, string token, string firstPath, string secondPath, CancellationToken ct, bool queueFirst = false,
        string? secondToken = null)
    {
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await using var blocker = new NpgsqlCommand("""
            SELECT 1 FROM retailflow.orders WHERE id = $1 FOR NO KEY UPDATE
            """, connection, transaction);
        blocker.Parameters.AddWithValue(orderId);
        Assert.Equal(1, await blocker.ExecuteScalarAsync(ct));

        var first = api.SendAsync(HttpMethod.Post, firstPath, token, ct);
        Task<HttpResponseMessage>? second = null;
        HttpResponseMessage[] responses = [];
        const string lockQuery = "SELECT * FROM retailflow.orders WHERE id";
        try
        {
            try
            {
                if (queueFirst)
                {
                    await PostgreSqlTestDatabase.WaitForBlockedStatementsAsync(db, lockQuery, ct);
                }

                second = api.SendAsync(HttpMethod.Post, secondPath, secondToken ?? token, ct);
                await PostgreSqlTestDatabase.WaitForBlockedStatementsAsync(db, lockQuery, ct, minimumCount: 2);
                Assert.False(first.IsCompleted);
                Assert.False(second.IsCompleted);
            }
            finally
            {
                await transaction.CommitAsync(ct);
                responses = second is null ? [await first] : await Task.WhenAll(first, second);
            }

            return responses;
        }
        catch
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }

            throw;
        }
    }

    [Theory]
    [InlineData(OrderStatus.Confirmed, "short-stock", "insufficient-stock")]
    [InlineData(OrderStatus.Confirmed, "underfunded-aggregate", "order-reservation-conflict")]
    [InlineData(OrderStatus.Confirmed, "missing-link", "order-reservation-conflict")]
    [InlineData(OrderStatus.Cancelled, "short-stock", "insufficient-stock")]
    [InlineData(OrderStatus.Cancelled, "underfunded-aggregate", "order-reservation-conflict")]
    [InlineData(OrderStatus.Cancelled, "missing-link", "order-reservation-conflict")]
    public Task OrderTerminalCommandsRejectInconsistentInventoryWithoutPartialWrites(OrderStatus target, string fixture, string errorCode) =>
        RunAsync(async (db, api, ct) =>
        {
            var (orderId, storeId, token) = await SeedReservedOrderAsync(db, api, ct);
            if (fixture == "missing-link")
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    ALTER TABLE retailflow.stock_reservations DISABLE TRIGGER tr_stock_reservations_immutable;
                    DELETE FROM retailflow.stock_reservations WHERE order_id = {orderId} AND product_id = {OrderLastProduct};
                    ALTER TABLE retailflow.stock_reservations ENABLE TRIGGER tr_stock_reservations_immutable;
                    """, ct);
            }
            else
            {
                if (fixture == "underfunded-aggregate")
                {
                    using var another = await SubmitOrderAsync(api, storeId, token, ct, key: "other-stock-owner");
                    Assert.Equal(HttpStatusCode.Created, another.StatusCode);
                }

                var reserved = fixture == "short-stock" ? 2 : 3;
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE retailflow.inventory SET reserved = {reserved} WHERE store_id = {storeId} AND product_id = {OrderLastProduct}
                    """, ct);
            }

            var before = await CaptureOrderWriteStateAsync(db, ct);
            using var metrics = new MessagingMetricProbe();
            var route = target == OrderStatus.Confirmed ? ConfirmRoute(orderId) : CancelRoute(orderId);
            using var response = await api.SendAsync(HttpMethod.Post, route, token, ct);
            await AssertOrderProblemAsync(response, HttpStatusCode.Conflict, errorCode, ct);
            if (target == OrderStatus.Confirmed)
            {
                var expected = errorCode == "insufficient-stock" ? "insufficient_stock" : "reservation_conflict";
                Assert.Equal(1d, metrics.Sum("retailflow.order.confirmations", ("outcome", expected)));
                Assert.Equal(0, metrics.TotalSamples("retailflow.order.reservations"));
            }
            else
            {
                Assert.Equal(0, metrics.TotalSamples("retailflow.order.confirmations"));
            }
            Assert.Equal(before, await CaptureOrderWriteStateAsync(db, ct));
        });

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public Task OrderConfirmationUsesTheExactDatabaseDeadline(int microsecondsFromExpiry)
    {
        var clock = new DatabaseClock { UtcNow = new DateTime(2040, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        return RunAsync(async (db, api, ct) =>
        {
            var (orderId, _, token) = await SeedReservedOrderAsync(db, api, ct);
            var deadline = await db.Orders.Where(row => row.Id == orderId).Select(row => row.ExpiresAtUtc).SingleAsync(ct);
            var decisionTime = deadline.AddMicroseconds(microsecondsFromExpiry);
            clock.UtcNow = decisionTime;
            var before = await ReadOrderInventoryAsync(db, ct);

            using var response = await api.SendAsync(HttpMethod.Post, ConfirmRoute(orderId), token, ct);
            if (microsecondsFromExpiry >= 0)
            {
                await AssertOrderProblemAsync(response, HttpStatusCode.Conflict, "order-expiry-reached", ct);
                await AssertNoConfirmationAsync(db, orderId, before, OrderStatus.Reserved, ct);
                return;
            }

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var order = await db.Orders.AsNoTracking().SingleAsync(row => row.Id == orderId, ct);
            Assert.Equal(OrderStatus.Confirmed, order.Status);
            Assert.Equal(decisionTime, order.ClosedAtUtc);
        }, clock);
    }

    [Theory]
    [InlineData(OrderStatus.Reserved, "order-expiry-reached")]
    [InlineData(OrderStatus.Cancelled, "order-state-conflict")]
    [InlineData(OrderStatus.Expired, "order-state-conflict")]
    public Task OrderConfirmationRejectsOverdueAndConflictingTerminalOrders(OrderStatus status, string errorCode) =>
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
            if (status == OrderStatus.Cancelled)
            {
                order.Cancel(actor.Id, CreatedAt.AddMinutes(1));
            }
            else if (status == OrderStatus.Expired)
            {
                order.Expire(order.ExpiresAtUtc);
            }

            if (status != OrderStatus.Reserved)
            {
                balance.SetQuantities(balance.OnHand, 0, order.ClosedAtUtc!.Value);
                await db.SaveChangesAsync(ct);
            }

            var before = await ReadOrderInventoryAsync(db, ct);
            using var response = await api.SendAsync(HttpMethod.Post, ConfirmRoute(order.Id), api.Token(subject), ct);
            await AssertOrderProblemAsync(response, HttpStatusCode.Conflict, errorCode, ct);
            await AssertNoConfirmationAsync(db, order.Id, before, status, ct);
        });

    [Fact]
    public Task OrderConfirmationRollsBackStockOrderMovementsAndOutboxWhenCommitFails() => RunAsync(async (db, api, ct) =>
    {
        var (orderId, _, token) = await SeedReservedOrderAsync(db, api, ct);
        var before = await ReadOrderInventoryAsync(db, ct);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION retailflow.fail_test_confirmation() RETURNS trigger
            LANGUAGE plpgsql AS $test$
            BEGIN
                IF EXISTS (SELECT 1 FROM retailflow.orders WHERE id = NEW.order_id AND status = 'confirmed')
                    AND (SELECT count(*) FROM retailflow.inventory_movements WHERE event_id = NEW.event_id AND kind = 'confirm') = 2
                    AND (SELECT sum(on_hand) FROM retailflow.inventory WHERE store_id = NEW.store_id) = 15 THEN
                    RAISE EXCEPTION 'Injected deferred confirmation failure' USING ERRCODE = '23514';
                END IF;
                RETURN NEW;
            END;
            $test$;
            CREATE CONSTRAINT TRIGGER tr_fail_test_confirmation
                AFTER INSERT ON retailflow.outbox_events DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW WHEN (NEW.event_type = 'order.confirmed') EXECUTE FUNCTION retailflow.fail_test_confirmation();
            """, ct);

        using var metrics = new MessagingMetricProbe();
        using var failed = await api.SendAsync(HttpMethod.Post, ConfirmRoute(orderId), token, ct);
        await AssertOrderProblemAsync(failed, HttpStatusCode.InternalServerError, "internal-error", ct);
        await AssertNoConfirmationAsync(db, orderId, before, OrderStatus.Reserved, ct);
        var reservations = await db.StockReservations.AsNoTracking().Where(row => row.OrderId == orderId).ToArrayAsync(ct);
        Assert.Equal(2, reservations.Length);
        Assert.All(reservations, row => Assert.Equal(StockReservationState.Active, row.State));

        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER tr_fail_test_confirmation ON retailflow.outbox_events", ct);
        using var recovered = await api.SendAsync(HttpMethod.Post, ConfirmRoute(orderId), token, ct);
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        Assert.Equal(1d, metrics.Sum("retailflow.order.confirmations", ("outcome", "error")));
        Assert.Equal(1d, metrics.Sum("retailflow.order.confirmations", ("outcome", "confirmed")));
        Assert.Equal(OrderStatus.Confirmed, await db.Orders.Where(row => row.Id == orderId).Select(row => row.Status).SingleAsync(ct));
    });

    [Fact]
    public Task OrderConfirmationRequiresWriteAccessToTheOwningStore() => RunAsync(async (db, api, ct) =>
    {
        var (orderId, storeId, _) = await SeedReservedOrderAsync(db, api, ct);
        var store = await db.Stores.SingleAsync(row => row.Id == storeId, ct);
        var viewer = User("confirmation-viewer");
        var outsider = User("confirmation-outsider");
        db.AddRange(viewer, outsider, Membership(viewer, store, StoreRoles.Viewer));
        await db.SaveChangesAsync(ct);

        var path = ConfirmRoute(orderId);
        var before = await ReadOrderInventoryAsync(db, ct);
        using var anonymous = await api.SendAsync(HttpMethod.Post, path, null, ct);
        await AssertContractProblemAsync(anonymous, HttpStatusCode.Unauthorized, ct);
        using var hidden = await api.SendAsync(HttpMethod.Post, path, api.Token(outsider.IdentitySubject), ct);
        await AssertContractProblemAsync(hidden, HttpStatusCode.NotFound, ct);
        using var denied = await api.SendAsync(HttpMethod.Post, path, api.Token(viewer.IdentitySubject), ct);
        await AssertContractProblemAsync(denied, HttpStatusCode.Forbidden, ct);
        await AssertNoConfirmationAsync(db, orderId, before, OrderStatus.Reserved, ct);
    });

    private static async Task<(Guid OrderId, Guid StoreId, string Token)> SeedReservedOrderAsync(
        RetailFlowDbContext db, PolicyApi api, CancellationToken ct)
    {
        var (storeId, subject) = await SeedOrderCreationAsync(db, ct);
        var token = api.Token(subject);
        using var created = await SubmitOrderAsync(api, storeId, token, ct, key: "terminal-order");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return (await ReadOrderIdAsync(created, ct), storeId, token);
    }

    private static async Task<Guid> ReadOrderIdAsync(HttpResponseMessage response, CancellationToken ct)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return body.RootElement.GetProperty("id").GetGuid();
    }

    private static string ConfirmRoute(Guid orderId) => $"{OrdersRoute}/{orderId:D}/confirm";

    private static async Task AssertNoConfirmationAsync(RetailFlowDbContext db, Guid id, List<OrderInventoryState> before,
        OrderStatus expected, CancellationToken ct)
    {
        Assert.Equal(before, await ReadOrderInventoryAsync(db, ct));
        Assert.Equal(expected, await db.Orders.Where(row => row.Id == id).Select(row => row.Status).SingleAsync(ct));
        Assert.False(await db.InventoryMovements.AnyAsync(row => row.OrderId == id && row.Kind == InventoryMovementKind.Confirm, ct));
        Assert.False(await db.OutboxEvents.AnyAsync(row => row.OrderId == id && row.EventType == OrderConfirmed.EventType, ct));
    }
}
