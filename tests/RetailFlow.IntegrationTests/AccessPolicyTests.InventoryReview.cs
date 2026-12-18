using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Fact]
    public Task InventoryReadPagesKeepConstantQueryCountsAndRecheckStoreMembership()
    {
        var sql = new ListQuerySql(_ => true);
        return RunAsync(async (db, api, ct) =>
        {
            var fixture = await SeedInventoryAsync(db, ct);
            var name = new string('é', Product.MaxNameLength);
            var reason = new string('漢', InventoryMovement.MaxReasonLength);
            var products = new List<Guid>();
            var movements = new List<Guid>();
            for (var index = 0; index < 101; index++)
            {
                var suffix = new string('É', Product.MaxSkuLength - 5);
                var product = InventoryProduct($"R{index:D3}-{suffix}", name);
                var balance = new InventoryBalance(fixture.Store.Id, product.Id, CreatedAt, reorderThreshold: 1);
                var movement = balance.ApplyMovement(Guid.NewGuid(), InventoryMovementKind.Receipt, 1, reason, Guid.NewGuid(), CreatedAt,
                    actorUserId: fixture.Manager.Id);
                db.AddRange(product, balance);
                products.Add(product.Id);
                movements.Add(movement.Id);
            }

            await db.SaveChangesAsync(ct);
            var token = api.Token(fixture.Manager.IdentitySubject);
            var store = fixture.Store.Id;
            var routes = new[]
            {
                ("Store inventory", $"{InventoryListPath(store)}?sort=name", "retailflow.inventory", 2),
                ("Low stock", $"{LowStockRoute}?storeId={store}", "retailflow.inventory", 3),
                ("Movement history", $"{MovementHistoryRoute}?storeId={store}", "retailflow.inventory_movements", 3)
            };
            var continuationPaths = new List<string>();
            foreach (var (label, route, relation, queryCount) in routes)
            {
                foreach (var limit in new[] { 1, 100 })
                {
                    sql.Commands.Clear();
                    var path = $"{route}&limit={limit}";
                    using var response = await api.SendAsync(HttpMethod.Get, path, token, ct);
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                    var bytes = await response.Content.ReadAsByteArrayAsync(ct);
                    using var body = JsonDocument.Parse(bytes);
                    Assert.Equal(limit, body.RootElement.GetProperty("items").GetArrayLength());
                    var cursor = body.RootElement.GetProperty("nextCursor").GetString();
                    Assert.NotNull(cursor);
                    var commands = sql.Commands.ToArray();
                    Assert.Equal(queryCount, commands.Length);
                    var query = Assert.Single(commands, command => command.Text.Contains($"FROM {relation} AS", StringComparison.Ordinal));
                    Assert.Contains("LIMIT", query.Text, StringComparison.Ordinal);
                    Assert.Contains(limit + 1, query.Parameters);
                    output.WriteLine($"{label}, limit {limit}: {commands.Length} SELECT commands, {bytes.Length} UTF-8 response bytes.");
                    if (limit == 100)
                    {
                        var continuation = InventoryNextPage(path, cursor);
                        using var final = await api.SendAsync(HttpMethod.Get, continuation, token, ct);
                        Assert.Equal(HttpStatusCode.OK, final.StatusCode);
                        using var finalBody = JsonDocument.Parse(await final.Content.ReadAsStringAsync(ct));
                        Assert.Equal(1, finalBody.RootElement.GetProperty("items").GetArrayLength());
                        Assert.Equal(JsonValueKind.Null, finalBody.RootElement.GetProperty("nextCursor").ValueKind);
                        continuationPaths.Add(continuation);
                    }
                }
            }

            foreach (var path in new[] { InventoryDetailPath(store, products[0]), $"{InventoryListPath(store)}/{products[0]}",
                         $"{StoreCollection}/{store}/inventory-movements/{movements[0]}" })
            {
                sql.Commands.Clear();
                using var response = await api.SendAsync(HttpMethod.Get, path, token, ct);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(2, sql.Commands.Count);
            }

            var grant = await db.StoreMemberships.SingleAsync(row => row.StoreId == store && row.UserId == fixture.Manager.Id, ct);
            grant.RevokedAt = CreatedAt.AddMinutes(1);
            await db.SaveChangesAsync(ct);
            foreach (var path in continuationPaths)
            {
                using var revoked = await api.SendAsync(HttpMethod.Get, path, token, ct);
                await AssertContractProblemAsync(revoked, HttpStatusCode.Forbidden, ct);
            }
        }, sql);
    }
}
