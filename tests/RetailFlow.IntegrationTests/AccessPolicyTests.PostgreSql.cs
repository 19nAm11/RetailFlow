using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RetailFlow.Api.Orders;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Fact]
    public Task ApiHostsWithIdenticalSeedsAndKeysKeepSeparateOrderLedgers() => RunAsync(async (db, api, ct) =>
    {
        const string key = "same-client-intent";
        var (storeId, subject) = await SeedOrderCreationAsync(db, ct);
        var token = api.Token(subject);
        using var first = await SubmitOrderAsync(api, storeId, token, ct, key);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var orderId = await ReadOrderIdAsync(first, ct);
        var committed = await CaptureOrderWriteStateAsync(db, ct);

        await RunAsync(async (other, secondApi, otherToken) =>
        {
            Assert.NotEqual(db.Database.GetDbConnection().Database, other.Database.GetDbConnection().Database);
            var seed = await SeedOrderCreationAsync(other, otherToken);
            Assert.Equal((storeId, subject), seed);
            Assert.Equal(SeedId.User(Issuer, subject), (await other.UserAccounts.SingleAsync(otherToken)).Id);
            Assert.False(await other.Orders.AnyAsync(otherToken));
            Assert.False(await other.IdempotencyRecords.AnyAsync(otherToken));

            using var second = await SubmitOrderAsync(secondApi, storeId, secondApi.Token(subject), otherToken, key, lastQuantity: 4);
            Assert.Equal(HttpStatusCode.Created, second.StatusCode);
            var secondId = await ReadOrderIdAsync(second, otherToken);
            Assert.NotEqual(orderId, secondId);
            Assert.Equal(secondId, (await other.Orders.AsNoTracking().SingleAsync(otherToken)).Id);
            Assert.Equal(4, (await other.Inventory.AsNoTracking().SingleAsync(b => b.ProductId == OrderLastProduct, otherToken)).Reserved);
        });

        using var replay = await SubmitOrderAsync(api, storeId, token, ct, key);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(orderId, await ReadOrderIdAsync(replay, ct));
        Assert.Equal(committed, await CaptureOrderWriteStateAsync(db, ct));
    });

    [Fact]
    public Task InventoryApiReadsOnlyCommittedPostgreSqlState() => RunAsync(async (db, api, ct) =>
    {
        var (storeId, subject) = await SeedOrderCreationAsync(db, ct);
        var token = api.Token(subject);
        var path = InventoryDetailPath(storeId, OrderFirstProduct);

        await using var writer = new NpgsqlConnection(db.Database.GetConnectionString());
        await writer.OpenAsync(ct);
        await using (var transaction = await writer.BeginTransactionAsync(ct))
        {
            await using var update = new NpgsqlCommand("""
                UPDATE retailflow.inventory SET on_hand = 17
                WHERE store_id = $1 AND product_id = $2 RETURNING on_hand
                """, writer, transaction);
            update.Parameters.AddWithValue(storeId);
            update.Parameters.AddWithValue(OrderFirstProduct);
            Assert.Equal(17, Assert.IsType<int>(await update.ExecuteScalarAsync(ct)));
            await AssertVisibleAsync(10);
            await transaction.CommitAsync(ct);
        }

        await AssertVisibleAsync(17);

        async Task AssertVisibleAsync(int onHand)
        {
            using var response = await api.SendAsync(HttpMethod.Get, path, token, ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            Assert.Equal((onHand, 0, onHand), InventoryQuantities(body.RootElement));
        }
    });

    [Theory]
    [InlineData(PostgresErrorCodes.UniqueViolation, "pk_inventory")]
    [InlineData(PostgresErrorCodes.CheckViolation, "ck_inventory_reserved_within_on_hand")]
    [InlineData(PostgresErrorCodes.ForeignKeyViolation, "fk_inventory_products")]
    public Task InventoryConstraintFailureRollsBackEarlierWritesAndLeavesTheApiUnchanged(string sqlState, string constraint) =>
        RunAsync(async (db, api, ct) =>
        {
            var (storeId, subject) = await SeedOrderCreationAsync(db, ct);
            var before = await CaptureOrderWriteStateAsync(db, ct);
            await using (var transaction = await db.Database.BeginTransactionAsync(ct))
            {
                Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE retailflow.inventory SET on_hand = 3
                    WHERE store_id = {storeId} AND product_id = {OrderFirstProduct}
                    """, ct));

                // Go below the domain validators to exercise the actual migrated constraints.
                var productId = sqlState == PostgresErrorCodes.ForeignKeyViolation ? SeedId.Product("missing") : OrderLastProduct;
                var failure = await Assert.ThrowsAsync<PostgresException>(() => sqlState switch
                {
                    PostgresErrorCodes.CheckViolation => db.Database.ExecuteSqlInterpolatedAsync($"""
                        UPDATE retailflow.inventory SET reserved = 11
                        WHERE store_id = {storeId} AND product_id = {OrderLastProduct}
                        """, ct),
                    PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.ForeignKeyViolation =>
                        db.Database.ExecuteSqlInterpolatedAsync($"""
                            INSERT INTO retailflow.inventory (store_id, product_id, on_hand, reserved, reorder_threshold, updated_at)
                            VALUES ({storeId}, {productId}, 10, 0, 0, {CreatedAt})
                            """, ct),
                    _ => throw new ArgumentOutOfRangeException(nameof(sqlState))
                });
                Assert.Equal(sqlState, failure.SqlState);
                Assert.Equal(constraint, failure.ConstraintName);
                await transaction.RollbackAsync(ct);
            }

            Assert.Equal(before, await CaptureOrderWriteStateAsync(db, ct));
            using var response = await api.SendAsync(HttpMethod.Get, InventoryDetailPath(storeId, OrderFirstProduct),
                api.Token(subject), ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            Assert.Equal((10, 0, 10), InventoryQuantities(body.RootElement));
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RevokedAccessCannotReplayOrProbeAnExistingOrderKey(bool disableAccount) => RunAsync(async (db, api, ct) =>
    {
        const string key = "original-cart";
        var (storeId, subject) = await SeedOrderCreationAsync(db, ct);
        var token = api.Token(subject);
        using var created = await SubmitOrderAsync(api, storeId, token, ct, key);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var orderId = await ReadOrderIdAsync(created, ct);
        var before = await CaptureOrderWriteStateAsync(db, ct);

        if (disableAccount)
        {
            (await db.UserAccounts.SingleAsync(ct)).DisabledAt = CreatedAt.AddMinutes(1);
        }
        else
        {
            (await db.StoreMemberships.SingleAsync(ct)).RevokedAt = CreatedAt.AddMinutes(1);
        }
        await db.SaveChangesAsync(ct);

        foreach (var quantity in new[] { 3, 4 })
        {
            using var denied = await SubmitOrderAsync(api, storeId, token, ct, key, lastQuantity: quantity);
            await AssertOrderProblemAsync(denied, HttpStatusCode.Forbidden, "forbidden", ct);
            Assert.False(denied.Headers.Contains(CreateOrderRequest.ReplayHeader));
            Assert.DoesNotContain(orderId.ToString("D"), await denied.Content.ReadAsStringAsync(ct));
        }

        using var detail = await api.SendAsync(HttpMethod.Get, $"{OrdersRoute}/{orderId:D}", token, ct);
        await AssertContractProblemAsync(detail, disableAccount ? HttpStatusCode.Forbidden : HttpStatusCode.NotFound, ct);
        Assert.Equal(before, await CaptureOrderWriteStateAsync(db, ct));
    });
}
