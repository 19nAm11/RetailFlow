using System.Net;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RetailFlow.Api.Orders;
using RetailFlow.Application.Access;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using RetailFlow.Infrastructure.Persistence;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Fact]
    public Task ConcurrentStoreOrdersForSameProductReserveAndConfirmIndependently() => RunAsync(async (db, api, ct) =>
    {
        var (north, south) = await SeedSharedProductAsync(db, northOnHand: 7, ct);
        var northToken = api.Token(north.Subject);
        var southToken = api.Token(south.Subject);
        var southOrderId = Guid.Empty;

        using var northReserved = await RunWhileStoreBalanceIsLockedAsync(db, north.Id, "UPDATE retailflow.inventory",
            () => SubmitSharedProductAsync(api, north.Id, northToken, 3, "north-cart", ct),
            async token =>
            {
                using var response = await SubmitSharedProductAsync(api, south.Id, southToken, 5, "south-cart", token);
                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
                southOrderId = await ReadOrderIdAsync(response, token);
                await AssertSharedProductBalancesAsync(db, north.Id, (7, 0), south.Id, (13, 5), token);
            }, ct);

        Assert.Equal(HttpStatusCode.Created, northReserved.StatusCode);
        var northOrderId = await ReadOrderIdAsync(northReserved, ct);
        await AssertSharedProductBalancesAsync(db, north.Id, (7, 3), south.Id, (13, 5), ct);

        using var southConfirmed = await RunWhileStoreBalanceIsLockedAsync(db, south.Id, "SELECT * FROM retailflow.inventory",
            () => api.SendAsync(HttpMethod.Post, ConfirmRoute(southOrderId), southToken, ct),
            async token =>
            {
                using var response = await api.SendAsync(HttpMethod.Post, ConfirmRoute(northOrderId), northToken, token);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                await AssertSharedProductBalancesAsync(db, north.Id, (4, 0), south.Id, (13, 5), token);
            }, ct);

        Assert.Equal(HttpStatusCode.OK, southConfirmed.StatusCode);
        await AssertSharedProductBalancesAsync(db, north.Id, (4, 0), south.Id, (8, 0), ct);
        var orders = await db.Orders.AsNoTracking().ToDictionaryAsync(row => row.Id, ct);
        var reservations = await db.StockReservations.AsNoTracking().ToDictionaryAsync(row => row.OrderId, ct);
        var movements = await db.InventoryMovements.AsNoTracking().ToDictionaryAsync(row => (row.OrderId!.Value, row.Kind), ct);
        var events = await db.OutboxEvents.AsNoTracking().ToDictionaryAsync(row => (row.OrderId!.Value, row.EventType), ct);
        Assert.Equal(2, orders.Count);
        Assert.Equal(2, reservations.Count);
        Assert.Equal(4, movements.Count);
        Assert.Equal(4, events.Count);
        foreach (var (orderId, scope, onHand, quantity) in new[] { (northOrderId, north, 7, 3), (southOrderId, south, 13, 5) })
        {
            var order = orders[orderId];
            Assert.Equal((scope.Id, scope.ActorId, scope.ActorId, OrderStatus.Confirmed),
                (order.StoreId, order.CreatedByUserId, order.ClosedByUserId, order.Status));
            var item = Assert.Single(order.Items);
            Assert.Equal((OrderFirstProduct, quantity), (item.ProductId, item.Quantity));
            var reservation = reservations[orderId];
            Assert.Equal((scope.Id, OrderFirstProduct, quantity, StockReservationState.Consumed),
                (reservation.StoreId, reservation.ProductId, reservation.Quantity, reservation.State));

            var reserve = movements[(orderId, InventoryMovementKind.Reserve)];
            var confirm = movements[(orderId, InventoryMovementKind.Confirm)];
            var reservedEvent = events[(orderId, OrderReserved.EventType)];
            var confirmedEvent = events[(orderId, OrderConfirmed.EventType)];
            Assert.Equal((scope.Id, scope.Id), (reservedEvent.StoreId, confirmedEvent.StoreId));
            Assert.Equal((scope.Id, OrderFirstProduct, reservedEvent.EventId, onHand, onHand, 0, quantity),
                (reserve.StoreId, reserve.ProductId, reserve.EventId, reserve.OnHandBefore, reserve.OnHandAfter,
                    reserve.ReservedBefore, reserve.ReservedAfter));
            Assert.Equal((scope.Id, OrderFirstProduct, confirmedEvent.EventId, onHand, onHand - quantity, quantity, 0),
                (confirm.StoreId, confirm.ProductId, confirm.EventId, confirm.OnHandBefore, confirm.OnHandAfter,
                    confirm.ReservedBefore, confirm.ReservedAfter));
        }
    });

    [Fact]
    public Task SharedSkuOrderCommandsEnforceStoreMembershipAndLocalStock() => RunAsync(async (db, api, ct) =>
    {
        var (north, south) = await SeedSharedProductAsync(db, northOnHand: 2, ct);
        var northToken = api.Token(north.Subject);
        var southToken = api.Token(south.Subject);
        using var shortage = await SubmitSharedProductAsync(api, north.Id, northToken, 3, "north-shortage", ct);
        await AssertOrderProblemAsync(shortage, HttpStatusCode.Conflict, "insufficient-stock", ct);
        await AssertSharedProductBalancesAsync(db, north.Id, (2, 0), south.Id, (13, 0), ct);

        using var northReserved = await SubmitSharedProductAsync(api, north.Id, northToken, 2, "north-cart", ct);
        using var southReserved = await SubmitSharedProductAsync(api, south.Id, southToken, 5, "south-cart", ct);
        Assert.Equal(HttpStatusCode.Created, northReserved.StatusCode);
        Assert.Equal(HttpStatusCode.Created, southReserved.StatusCode);
        var northOrderId = await ReadOrderIdAsync(northReserved, ct);
        var southOrderId = await ReadOrderIdAsync(southReserved, ct);

        using var deniedSouth = await SubmitSharedProductAsync(api, south.Id, northToken, 1, "wrong-store-north", ct);
        using var deniedNorth = await SubmitSharedProductAsync(api, north.Id, southToken, 1, "wrong-store-south", ct);
        await AssertOrderProblemAsync(deniedSouth, HttpStatusCode.Forbidden, "forbidden", ct);
        await AssertOrderProblemAsync(deniedNorth, HttpStatusCode.Forbidden, "forbidden", ct);

        using var hiddenSouth = await api.SendAsync(HttpMethod.Post, $"{ConfirmRoute(southOrderId)}?storeId={north.Id:D}", northToken, ct);
        using var hiddenNorth = await api.SendAsync(HttpMethod.Post, $"{ConfirmRoute(northOrderId)}?storeId={south.Id:D}", southToken, ct);
        await AssertOrderProblemAsync(hiddenSouth, HttpStatusCode.NotFound, "not-found", ct);
        await AssertOrderProblemAsync(hiddenNorth, HttpStatusCode.NotFound, "not-found", ct);

        await AssertSharedProductBalancesAsync(db, north.Id, (2, 2), south.Id, (13, 5), ct);
        Assert.Equal(new[] { OrderStatus.Reserved, OrderStatus.Reserved }, await db.Orders.Select(row => row.Status).ToArrayAsync(ct));
        Assert.Equal(new[] { "north-cart", "south-cart" },
            await db.IdempotencyRecords.OrderBy(row => row.IdempotencyKey).Select(row => row.IdempotencyKey).ToArrayAsync(ct));
        Assert.Equal(new[] { OrderReserved.EventType, OrderReserved.EventType }, await db.OutboxEvents.Select(row => row.EventType).ToArrayAsync(ct));
        Assert.Equal(new[] { InventoryMovementKind.Reserve, InventoryMovementKind.Reserve },
            await db.InventoryMovements.Select(row => row.Kind).ToArrayAsync(ct));
    });

    [Fact]
    public Task ZeroQuantitySmokeProbeCannotCreateAnOrder() => RunAsync(async (db, api, ct) =>
    {
        var (north, south) = await SeedSharedProductAsync(db, northOnHand: 2, ct);
        using var anonymous = await SubmitSharedProductAsync(api, north.Id, null, 0, "smoke-denied", ct);
        await AssertOrderProblemAsync(anonymous, HttpStatusCode.Unauthorized, "authentication-required", ct);
        using var authenticated = await SubmitSharedProductAsync(api, north.Id, api.Token(north.Subject), 0, "smoke-invalid", ct);
        await AssertOrderProblemAsync(authenticated, HttpStatusCode.BadRequest, "validation-failed", ct);

        await AssertSharedProductBalancesAsync(db, north.Id, (2, 0), south.Id, (13, 0), ct);
        Assert.False(await db.Orders.AnyAsync(ct));
        Assert.False(await db.StockReservations.AnyAsync(ct));
        Assert.False(await db.IdempotencyRecords.AnyAsync(ct));
        Assert.False(await db.InventoryMovements.AnyAsync(ct));
        Assert.False(await db.OutboxEvents.AnyAsync(ct));
    });

    private static async Task<HttpResponseMessage> RunWhileStoreBalanceIsLockedAsync(RetailFlowDbContext db, Guid storeId,
        string statement, Func<Task<HttpResponseMessage>> sendBlocked, Func<CancellationToken, Task> runIndependent, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct);
        await using var gate = await connection.BeginTransactionAsync(ct);
        await using var blocker = new NpgsqlCommand("""
            SELECT 1 FROM retailflow.inventory WHERE store_id = $1 AND product_id = $2 FOR NO KEY UPDATE
            """, connection, gate);
        blocker.Parameters.AddWithValue(storeId);
        blocker.Parameters.AddWithValue(OrderFirstProduct);
        Assert.Equal(1, await blocker.ExecuteScalarAsync(ct));

        var blocked = sendBlocked();
        HttpResponseMessage? response = null;
        try
        {
            try
            {
                await PostgreSqlTestDatabase.WaitForBlockedStatementsAsync(db, statement, ct);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                await runIndependent(timeout.Token);
                Assert.False(blocked.IsCompleted);
            }
            finally
            {
                await gate.RollbackAsync(CancellationToken.None);
                response = await blocked;
            }

            return response;
        }
        catch
        {
            response?.Dispose();
            throw;
        }
    }

    private static Task<HttpResponseMessage> SubmitSharedProductAsync(PolicyApi api, Guid storeId, string? token, int quantity,
        string key, CancellationToken ct) =>
        api.SendAsync(HttpMethod.Post, CreateOrderRequest.Route, token, ct,
            new { storeId, items = new[] { new { productId = OrderFirstProduct, quantity } } }, idempotencyKey: key);

    private static async Task AssertSharedProductBalancesAsync(RetailFlowDbContext db, Guid northId, (int OnHand, int Reserved) north,
        Guid southId, (int OnHand, int Reserved) south, CancellationToken ct)
    {
        var balances = await db.Inventory.AsNoTracking().ToDictionaryAsync(row => row.StoreId, ct);
        Assert.Equal(2, balances.Count);
        Assert.All(balances.Values, row => Assert.Equal(OrderFirstProduct, row.ProductId));
        Assert.Equal(north, (balances[northId].OnHand, balances[northId].Reserved));
        Assert.Equal(south, (balances[southId].OnHand, balances[southId].Reserved));
    }

    private static async Task<(StoreOrderScope North, StoreOrderScope South)> SeedSharedProductAsync(RetailFlowDbContext db,
        int northOnHand, CancellationToken ct)
    {
        var north = MakeStore("NORTH");
        var south = MakeStore("SOUTH");
        var northStaff = User("north-associate");
        var southStaff = User("south-associate");
        db.AddRange(north, south, northStaff, southStaff, Membership(northStaff, north, StoreRoles.Associate),
            Membership(southStaff, south, StoreRoles.Associate),
            new Product(OrderFirstProduct, "SHARED", "Shared Product", null, 2m, CreatedAt),
            new InventoryBalance(north.Id, OrderFirstProduct, CreatedAt, onHand: northOnHand),
            new InventoryBalance(south.Id, OrderFirstProduct, CreatedAt, onHand: 13));
        await db.SaveChangesAsync(ct);
        return (new StoreOrderScope(north.Id, northStaff.Id, northStaff.IdentitySubject),
            new StoreOrderScope(south.Id, southStaff.Id, southStaff.IdentitySubject));
    }

    private sealed record StoreOrderScope(Guid Id, Guid ActorId, string Subject);
}
