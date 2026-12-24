using System.Net;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Domain.Inventory;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Fact]
    public Task InventorySqlBindsLiteralSearchAndStoredCursorText()
    {
        var sql = new SqlCapture(text => text.Contains("retailflow.inventory", StringComparison.Ordinal));
        return RunAsync(async (db, api, ct) =>
        {
            var (storeId, token) = await SeedContractAsync(db, api, ct);
            const string search = @"O'Brien 50%_\Kit; {0}";
            var first = InventoryProduct("LIT-A", search + " A", SeedId.Product("LIT-A"));
            var second = InventoryProduct("LIT-B", search + " B", SeedId.Product("LIT-B"));
            var decoy = InventoryProduct("LIT-C", @"O'Brien 500X\Kit; {0} C", SeedId.Product("LIT-C"));
            foreach (var product in new[] { first, second, decoy })
            {
                db.AddRange(product, new InventoryBalance(storeId, product.Id, CreatedAt, reorderThreshold: 1));
            }
            await db.SaveChangesAsync(ct);

            var path = $"{InventoryListPath(storeId)}?sort=name&limit=1&search={Uri.EscapeDataString(search)}";
            var page = await ReadInventoryPageAsync(api, path, token, ct);
            Assert.Equal(first.Sku, Assert.Single(InventorySkus(page.Items)));
            var next = await ReadInventoryPageAsync(api, InventoryNextPage(path, page.Cursor), token, ct);
            Assert.Equal(second.Sku, Assert.Single(InventorySkus(next.Items)));
            Assert.Null(next.Cursor);

            Assert.Equal(2, sql.Commands.Count);
            Assert.All(sql.Commands, command =>
            {
                Assert.DoesNotContain("Brien", command.Text, StringComparison.OrdinalIgnoreCase);
                Assert.Contains(@"%O'Brien 50\%\_\\Kit; {0}%", command.Parameters);
                Assert.Contains(storeId, command.Parameters);
            });
            Assert.Contains(first.Name, sql.Commands.Last().Parameters);
            Assert.Contains(first.Id, sql.Commands.Last().Parameters);
        }, sql);
    }

    [Fact]
    public Task InventorySqlRejectsExpressionsAndUnknownFiltersBeforeReadingStock()
    {
        var sql = new SqlCapture(text => text.Contains("retailflow.inventory", StringComparison.Ordinal));
        return RunAsync(async (db, api, ct) =>
        {
            var (storeId, token) = await SeedContractAsync(db, api, ct);
            var http = new ContractClient(api, token, ct);
            foreach (var path in new[]
            {
                $"{InventoryListPath(storeId)}?sort=name%20desc",
                $"{InventoryListPath(storeId)}?sort=sku&sort=-name",
                $"{LowStockRoute}?storeId={storeId}&sort=name,sku",
                $"{ReplenishmentRoute}?storeId={storeId}&sort=lower(name)",
                $"{MovementHistoryRoute}?storeId={storeId}&sort=occurredAt%3B",
                $"{MovementHistoryRoute}?storeId={storeId}&kind=receipt,correction",
                $"{MovementHistoryRoute}?storeId={storeId}&worker_name=expiry"
            })
            {
                await http.ErrorAsync(HttpMethod.Get, path, HttpStatusCode.BadRequest, "validation-failed");
            }
            Assert.Empty(sql.Commands);
        }, sql);
    }

    [Fact]
    public Task InventorySqlBindsReceiptInitializationLocksAndAuditText()
    {
        var sql = new SqlCapture(text => text.Contains("retailflow.inventory", StringComparison.Ordinal));
        return RunAsync(async (db, api, ct) =>
        {
            var fixture = await SeedInventoryAsync(db, ct);
            const string reason = @"O'Brien's crate; 50%_\Kit {0} @dock";
            using var response = await api.SendAsync(HttpMethod.Post, AdjustmentsRoute, api.Token(fixture.Manager.IdentitySubject),
                ct, fixture.Input with { Reason = reason });
            await HttpContract.SuccessAsync(response, HttpStatusCode.Created, ct);
            var movement = await db.InventoryMovements.AsNoTracking().SingleAsync(ct);
            Assert.Equal(reason, movement.Reason);
            Assert.Equal(5, movement.OnHandAfter);

            var insert = Assert.Single(sql.Commands, c => c.Text.StartsWith(InventoryWriteProbe.InitializeBalance, StringComparison.Ordinal));
            var locks = sql.Commands.Where(c => c.Text.StartsWith(InventoryWriteProbe.LockBalance, StringComparison.Ordinal)).ToArray();
            Assert.Equal(2, locks.Length);
            Assert.All(locks.Append(insert), command =>
            {
                Assert.True(command.InTransaction);
                Assert.Contains(fixture.Store.Id, command.Parameters);
                Assert.Contains(fixture.Product.Id, command.Parameters);
            });
            Assert.Contains(sql.Commands, c => c.InTransaction && c.Parameters.Contains(reason));
            Assert.All(sql.Commands, c => Assert.DoesNotContain("Brien", c.Text, StringComparison.OrdinalIgnoreCase));
        }, sql);
    }

    [Fact]
    public Task InventorySqlBindsOrderKeyProductArraysAndGuardedReservations()
    {
        var sql = new SqlCapture(text => text.Contains("retailflow.", StringComparison.Ordinal));
        return RunAsync(async (db, api, ct) =>
        {
            var (storeId, token) = await SeedContractAsync(db, api, ct);
            const string key = "inventory.sql_bind-42";
            using var created = await SubmitOrderAsync(api, storeId, token, ct, key);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var id = await ReadOrderIdAsync(created, ct);
            using var confirmed = await api.SendAsync(HttpMethod.Post, ConfirmRoute(id), token, ct);
            await HttpContract.SuccessAsync(confirmed, HttpStatusCode.OK, ct);

            Assert.All(sql.Commands, command =>
            {
                Assert.DoesNotContain(key, command.Text, StringComparison.Ordinal);
                Assert.DoesNotContain(storeId.ToString(), command.Text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(OrderFirstProduct.ToString(), command.Text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(OrderLastProduct.ToString(), command.Text, StringComparison.OrdinalIgnoreCase);
            });
            foreach (var operation in new[] { "INSERT INTO", "UPDATE" })
            {
                var claim = Assert.Single(sql.Commands, c => c.Text.StartsWith($"{operation} retailflow.idempotency_records", StringComparison.Ordinal));
                Assert.Contains(key, claim.Parameters);
                Assert.True(claim.InTransaction);
            }

            foreach (var table in new[] { "products", "inventory" })
            {
                var locked = Assert.Single(sql.Commands, c => c.Text.Contains($"FROM retailflow.{table}", StringComparison.Ordinal)
                    && c.Text.Contains("ANY", StringComparison.Ordinal) && c.Text.Contains("FOR ", StringComparison.Ordinal));
                Assert.True(locked.InTransaction);
                var ids = Assert.Single(locked.Parameters.OfType<Guid[]>());
                Assert.Equal(new[] { OrderFirstProduct, OrderLastProduct }.Order(), ids.Order());
            }

            var reservations = sql.Commands.Where(c => c.Text.StartsWith("UPDATE retailflow.inventory", StringComparison.Ordinal)
                && c.Text.Contains("SET reserved = reserved +", StringComparison.Ordinal)).ToArray();
            Assert.Equal(2, reservations.Length);
            foreach (var (productId, quantity) in new[] { (OrderFirstProduct, 2), (OrderLastProduct, 3) })
            {
                var update = Assert.Single(reservations, c => c.Parameters.Contains(productId));
                Assert.True(update.InTransaction);
                Assert.Contains(storeId, update.Parameters);
                Assert.Contains(quantity, update.Parameters);
                // Both uses of the requested quantity must stay bound in the same statement.
                Assert.Contains("SET reserved = reserved + @", update.Text, StringComparison.Ordinal);
                Assert.Contains("on_hand - reserved >= @", update.Text, StringComparison.Ordinal);
                Assert.Contains("RETURNING", update.Text, StringComparison.Ordinal);
                var balance = await db.Inventory.AsNoTracking().SingleAsync(b => b.StoreId == storeId && b.ProductId == productId, ct);
                Assert.Equal((10 - quantity, 0), (balance.OnHand, balance.Reserved));
            }
        }, sql);
    }
}
