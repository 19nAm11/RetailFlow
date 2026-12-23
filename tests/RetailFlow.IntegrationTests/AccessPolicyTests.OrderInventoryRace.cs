using System.Net;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RetailFlow.Application.Access;
using RetailFlow.Domain.Inventory;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task OrderReservationAndPhysicalCorrectionCompeteForTheSameAvailableUnits(bool orderFirst) => RunAsync(async (db, api, ct) =>
    {
        var (storeId, subject) = await SeedOrderCreationAsync(db, ct, onHand: 3);
        var store = await db.Stores.SingleAsync(ct);
        var manager = User("race-stock-manager");
        db.AddRange(manager, Membership(manager, store, StoreRoles.Manager));
        await db.SaveChangesAsync(ct);
        var orderToken = api.Token(subject);
        var managerToken = api.Token(manager.IdentitySubject);
        var correction = new CorrectionInput(storeId, OrderLastProduct, "correction", -3, "COUNT_LOSS");

        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct);
        await using var blocker = await connection.BeginTransactionAsync(ct);
        await using var hold = new NpgsqlCommand("""
            SELECT on_hand FROM retailflow.inventory WHERE store_id = $1 AND product_id = $2 FOR NO KEY UPDATE
            """, connection, blocker);
        hold.Parameters.AddWithValue(storeId);
        hold.Parameters.AddWithValue(OrderLastProduct);
        Assert.Equal(3, await hold.ExecuteScalarAsync(ct));

        var first = SendAsync(orderFirst);
        Task<HttpResponseMessage> second;
        try
        {
            await WaitForWriteAsync(orderFirst);
            second = SendAsync(!orderFirst);
            await WaitForWriteAsync(!orderFirst);
        }
        finally
        {
            await blocker.RollbackAsync(ct);
        }

        using var winner = await first;
        using var loser = await second;
        Assert.Equal(HttpStatusCode.Created, winner.StatusCode);
        await AssertOrderProblemAsync(loser, HttpStatusCode.Conflict, "insufficient-stock", ct);

        await AssertStockInvariantsAsync(db, ct);
        var balances = await db.Inventory.AsNoTracking().OrderBy(balance => balance.ProductId).ToArrayAsync(ct);
        Assert.Equal(orderFirst ? new[] { (3, 2), (3, 3) } : new[] { (3, 0), (0, 0) },
            balances.Select(balance => (balance.OnHand, balance.Reserved)));
        var movements = await db.InventoryMovements.AsNoTracking().ToArrayAsync(ct);
        Assert.Equal(orderFirst ? 2 : 1, movements.Length);
        var envelope = await db.OutboxEvents.AsNoTracking().SingleAsync(ct);
        Assert.All(movements, movement =>
        {
            Assert.Equal(orderFirst ? InventoryMovementKind.Reserve : InventoryMovementKind.Correction, movement.Kind);
            Assert.Equal(envelope.EventId, movement.EventId);
            Assert.Equal(ReadCorrelation(winner), movement.CorrelationId);
            Assert.NotEqual(ReadCorrelation(loser), movement.CorrelationId);
            Assert.Equal(orderFirst ? SeedId.User(Issuer, subject) : manager.Id, movement.ActorUserId);
            var quantity = movement.ProductId == OrderFirstProduct ? 2 : 3;
            Assert.Equal((3, 0), (movement.OnHandBefore, movement.ReservedBefore));
            Assert.Equal(orderFirst ? (3, quantity) : (0, 0), (movement.OnHandAfter, movement.ReservedAfter));
        });
        Assert.Equal(orderFirst ? 1 : 0, await db.Orders.CountAsync(ct));
        Assert.Equal(orderFirst ? 2 : 0, await db.StockReservations.CountAsync(ct));
        Assert.Equal(orderFirst ? 1 : 0, await db.IdempotencyRecords.CountAsync(ct));
        Assert.Equal(orderFirst ? 1 : 0, await db.OrderEvents.CountAsync(ct));

        Task<HttpResponseMessage> SendAsync(bool order) => order
            ? SubmitOrderAsync(api, storeId, orderToken, ct, key: "order-stock-race")
            : api.SendAsync(HttpMethod.Post, AdjustmentsRoute, managerToken, ct, correction);

        Task WaitForWriteAsync(bool order) => PostgreSqlTestDatabase.WaitForBlockedStatementsAsync(db,
            order ? "UPDATE retailflow.inventory" : "SELECT * FROM retailflow.inventory", ct);
    });
}
