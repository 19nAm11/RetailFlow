using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using RetailFlow.Application.Access;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Fact]
    public Task InventoryListSearchProjectsOnlyRecordedStockAtTheSelectedStore()
    {
        var sql = new ListQuerySql(command => command.Contains("FROM retailflow.inventory", StringComparison.Ordinal));
        return RunAsync(async (db, api, ct) =>
        {
            var data = await SeedStoreResourcesAsync(db, ct);
            var token = api.Token(data.Staff.IdentitySubject);
            var path = InventoryListPath(data.North.Id);
            var byName = InventoryProduct("A-01", "Édition Mug 100%_Sale\\Kit");
            var bySku = InventoryProduct("MUG-02", "Thermos");
            bySku.SetActive(false, CreatedAt);
            var catalogOnly = InventoryProduct("MUG-03", "Catalog mug");
            var otherStoreOnly = InventoryProduct("MUG-04", "Other-store mug");
            db.Products.AddRange(byName, bySku, catalogOnly, otherStoreOnly);
            db.Inventory.AddRange(new InventoryBalance(data.North.Id, byName.Id, CreatedAt, onHand: 12, reserved: 5, reorderThreshold: 7),
                new InventoryBalance(data.North.Id, bySku.Id, CreatedAt),
                new InventoryBalance(data.South.Id, byName.Id, CreatedAt, onHand: 99),
                new InventoryBalance(data.South.Id, otherStoreOnly.Id, CreatedAt, onHand: 3));
            await db.SaveChangesAsync(ct);

            var page = await ReadInventoryPageAsync(api, $"{path}?search=%20mUg%20", token, ct);
            Assert.Equal(new[] { "A-01", "MUG-02" }, InventorySkus(page.Items));
            Assert.Null(page.Cursor);
            var first = page.Items[0];
            Assert.Equal(new[] { "available", "currency", "isActive", "isLowStock", "name", "onHand", "productId", "reorderThreshold", "reserved", "sku", "storeId", "unitPrice", "updatedAt" },
                first.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
            Assert.Equal(data.North.Id, first.GetProperty("storeId").GetGuid());
            Assert.Equal(byName.Id, first.GetProperty("productId").GetGuid());
            Assert.Equal(byName.Name, first.GetProperty("name").GetString());
            Assert.Equal((2.99m, "USD"), (first.GetProperty("unitPrice").GetDecimal(), first.GetProperty("currency").GetString()));
            Assert.Equal((12, 5, 7), InventoryQuantities(first));
            Assert.Equal(7, first.GetProperty("reorderThreshold").GetInt32());
            Assert.True(first.GetProperty("isLowStock").GetBoolean());
            Assert.Equal(CreatedAt, first.GetProperty("updatedAt").GetDateTime());
            Assert.False(page.Items[1].GetProperty("isActive").GetBoolean());
            Assert.Equal((0, 0, 0), InventoryQuantities(page.Items[1]));
            Assert.Equal(0, page.Items[1].GetProperty("reorderThreshold").GetInt32());
            Assert.True(page.Items[1].GetProperty("isLowStock").GetBoolean());
            Assert.Equal("A-01", Assert.Single(InventorySkus((await ReadInventoryPageAsync(api, $"{path}?search=%C3%A9DITION&sku=%20a-01%20", token, ct)).Items)));
            Assert.Empty((await ReadInventoryPageAsync(api, $"{path}?search=mug&sku=SKU-01", token, ct)).Items);
            Assert.Empty((await ReadInventoryPageAsync(api, $"{path}?search=absent", token, ct)).Items);

            sql.Commands.Clear();
            var literal = await ReadInventoryPageAsync(api, $"{path}?search={Uri.EscapeDataString("100%_sale\\kit")}&limit=1", token, ct);
            Assert.Equal("A-01", Assert.Single(InventorySkus(literal.Items)));
            var command = Assert.Single(sql.Commands);
            Assert.Contains("ILIKE", command.Text, StringComparison.Ordinal);
            Assert.Contains("LIMIT", command.Text, StringComparison.Ordinal);
            Assert.Contains("on_hand -", command.Text, StringComparison.Ordinal);
            Assert.Contains(data.North.Id, command.Parameters);
            Assert.Contains(2, command.Parameters);
            Assert.Contains("%100\\%\\_sale\\\\kit%", command.Parameters);
            Assert.DoesNotContain("100%_sale", command.Text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("description", command.Text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("created_at", command.Text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("reorder_threshold", command.Text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("COUNT(", command.Text, StringComparison.OrdinalIgnoreCase);
        }, sql);
    }

    [Fact]
    public Task InventoryListPaginatesInBothDirectionsWithStableProductIdTies() => RunAsync(async (db, api, ct) =>
    {
        var store = MakeStore("STOCK");
        var viewer = User("inventory-viewer");
        db.AddRange(store, viewer, Membership(viewer, store, StoreRoles.Viewer));
        await db.SaveChangesAsync(ct);
        var path = InventoryListPath(store.Id);
        var token = api.Token(viewer.IdentitySubject);
        var empty = await ReadInventoryPageAsync(api, path, token, ct);
        Assert.Empty(empty.Items);
        Assert.Null(empty.Cursor);

        var products = Enumerable.Range(1, 102).Select(number => InventoryProduct($"RF-{103 - number:D3}", "Same name",
            new Guid(number, 0, 0, new byte[8]))).ToArray();
        db.Products.AddRange(products.Reverse());
        db.Inventory.AddRange(products.Reverse().Select(product => new InventoryBalance(store.Id, product.Id, CreatedAt)));
        await db.SaveChangesAsync(ct);

        var defaultPage = await ReadInventoryPageAsync(api, path, token, ct);
        Assert.Equal(products.Reverse().Take(25).Select(product => product.Sku), InventorySkus(defaultPage.Items));
        Assert.NotNull(defaultPage.Cursor);
        var largestPath = $"{path}?sort=-sku&limit=100";
        var largest = await ReadInventoryPageAsync(api, largestPath, token, ct);
        Assert.Equal(products.Take(100).Select(product => product.Sku), InventorySkus(largest.Items));
        var remainder = await ReadInventoryPageAsync(api, InventoryNextPage(largestPath, largest.Cursor), token, ct);
        Assert.Equal(products.Skip(100).Select(product => product.Sku), InventorySkus(remainder.Items));
        Assert.Null(remainder.Cursor);

        foreach (var (sort, expected) in new[] { ("name", products.Take(4)), ("-name", products.Reverse().Take(4)) })
        {
            var sorted = $"{path}?sort={sort}&limit=2";
            var first = await ReadInventoryPageAsync(api, sorted, token, ct);
            var second = await ReadInventoryPageAsync(api, InventoryNextPage(sorted, first.Cursor), token, ct);
            Assert.Equal(expected.Select(product => product.Id), first.Items.Concat(second.Items).Select(item => item.GetProperty("productId").GetGuid()));
        }
    });

    [Fact]
    public Task InventoryListRejectsInvalidParametersAndBindsCursorToActorStoreAndQuery() => RunAsync(async (db, api, ct) =>
    {
        var data = await SeedStoreResourcesAsync(db, ct);
        var actor = User("cursor-actor");
        var secondActor = User("cursor-other-actor");
        var extra = InventoryProduct("SKU-02", "Second product");
        db.AddRange(actor, secondActor, Membership(actor, data.North, StoreRoles.Viewer), Membership(actor, data.South, StoreRoles.Viewer),
            Membership(secondActor, data.North, StoreRoles.Viewer), extra, new InventoryBalance(data.North.Id, extra.Id, CreatedAt));
        await db.SaveChangesAsync(ct);
        var token = api.Token(actor.IdentitySubject);
        var path = InventoryListPath(data.North.Id);
        foreach (var (query, field) in new[]
                 {
                     ("sort=onHand", "sort"), ("sort=", "sort"), ("limit=0", "limit"), ("limit=-1", "limit"),
                     ("limit=101", "limit"), ("limit=NaN", "limit"), ("search=%20", "search"), ("search=mug%00kit", "search"),
                     ($"search={new string('x', Product.MaxNameLength + 1)}", "search"), ("sku=", "sku"),
                     ("offset=1", "query"), ("storeId=other", "query")
                 })
        {
            using var response = await api.SendAsync(HttpMethod.Get, $"{path}?{query}", token, ct);
            await AssertContractProblemAsync(response, HttpStatusCode.BadRequest, ct);
            using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            Assert.True(problem.RootElement.TryGetProperty("errors", out var errors) && errors.TryGetProperty(field, out _),
                $"Expected a validation error for {field} with query {query}.");
        }

        using var duplicate = await api.SendAsync(HttpMethod.Get, $"{path}?search=sku&search=other", token, ct);
        await AssertContractProblemAsync(duplicate, HttpStatusCode.BadRequest, ct);

        var filtered = $"{path}?search=sku&limit=1";
        var page = await ReadInventoryPageAsync(api, filtered, token, ct);
        Assert.Equal("SKU-01", Assert.Single(InventorySkus(page.Items)));
        var next = await ReadInventoryPageAsync(api, InventoryNextPage($"{path}?search=%20sku%20&sort=sku&limit=1", page.Cursor), token, ct);
        Assert.Equal("SKU-02", Assert.Single(InventorySkus(next.Items)));
        Assert.Null(next.Cursor);

        foreach (var changed in new[] { $"{path}?search=product&limit=1", $"{filtered}&sku=SKU-01", $"{filtered}&sort=-sku",
                     $"{path}?search=sku&limit=2", $"{InventoryListPath(data.South.Id)}?search=sku&limit=1" })
        {
            await ExpectCursorErrorAsync(changed, page.Cursor, token);
        }

        await ExpectCursorErrorAsync(filtered, page.Cursor, api.Token(secondActor.IdentitySubject));
        await ExpectCursorErrorAsync(filtered, "tampered", token);

        async Task ExpectCursorErrorAsync(string link, string? cursor, string bearer)
        {
            using var response = await api.SendAsync(HttpMethod.Get, InventoryNextPage(link, cursor), bearer, ct);
            await AssertContractProblemAsync(response, HttpStatusCode.BadRequest, ct, "invalid-cursor");
        }
    });

    [Fact]
    public Task InventoryListDeniesOtherStoresAndPreservesMfaAdminAccessToDisabledStores() => RunAsync(async (db, api, ct) =>
    {
        var data = await SeedStoreResourcesAsync(db, ct);
        var admin = User("inventory-admin", isAdmin: true);
        db.UserAccounts.Add(admin);
        await db.SaveChangesAsync(ct);
        var staff = api.Token(data.Staff.IdentitySubject);
        var adminToken = api.Token(admin.IdentitySubject, mfa: true);
        var path = InventoryListPath(data.North.Id);

        var north = await ReadInventoryPageAsync(api, path, staff, ct);
        Assert.Equal((6, 1, 5), InventoryQuantities(Assert.Single(north.Items)));
        using var other = await api.SendAsync(HttpMethod.Get, InventoryListPath(data.South.Id), staff, ct);
        await AssertContractProblemAsync(other, HttpStatusCode.Forbidden, ct);
        using var unknown = await api.SendAsync(HttpMethod.Get, InventoryListPath(Guid.NewGuid()), staff, ct);
        await AssertContractProblemAsync(unknown, HttpStatusCode.Forbidden, ct);
        using var malformed = await api.SendAsync(HttpMethod.Get, $"{StoreCollection}/invalid/inventory", staff, ct);
        await AssertContractProblemAsync(malformed, HttpStatusCode.NotFound, ct);

        data.North.SetActive(false, CreatedAt.AddMinutes(1));
        await db.SaveChangesAsync(ct);
        using var suspended = await api.SendAsync(HttpMethod.Get, path, staff, ct);
        await AssertContractProblemAsync(suspended, HttpStatusCode.Forbidden, ct);
        var historical = await ReadInventoryPageAsync(api, path, adminToken, ct);
        Assert.Equal((6, 1, 5), InventoryQuantities(Assert.Single(historical.Items)));
    });

    private static Product InventoryProduct(string sku, string name, Guid? id = null) =>
        new(id ?? Guid.NewGuid(), sku, name, "Full catalog detail", 2.99m, CreatedAt);

    private static string InventoryListPath(Guid storeId) => $"{StoreCollection}/{storeId}/inventory";

    private static IEnumerable<string?> InventorySkus(JsonElement[] items) => items.Select(item => item.GetProperty("sku").GetString());

    private static (int OnHand, int Reserved, int Available) InventoryQuantities(JsonElement item) =>
        (item.GetProperty("onHand").GetInt32(), item.GetProperty("reserved").GetInt32(), item.GetProperty("available").GetInt32());

    private static async Task<(JsonElement[] Items, string? Cursor)> ReadInventoryPageAsync(PolicyApi api, string path, string token, CancellationToken ct)
    {
        using var response = await api.SendAsync(HttpMethod.Get, path, token, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var page = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return (page.RootElement.GetProperty("items").EnumerateArray().Select(item => item.Clone()).ToArray(),
            page.RootElement.GetProperty("nextCursor").GetString());
    }

    private static string InventoryNextPage(string path, string? cursor)
    {
        Assert.NotNull(cursor);
        return $"{path}&cursor={Uri.EscapeDataString(cursor)}";
    }

    private sealed class ListQuerySql(Func<string, bool> matches) : DbCommandInterceptor
    {
        public ConcurrentQueue<(string Text, object?[] Parameters)> Commands { get; } = new();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (matches(command.CommandText))
            {
                Commands.Enqueue((command.CommandText, command.Parameters.Cast<DbParameter>().Select(parameter => parameter.Value).ToArray()));
            }

            return ValueTask.FromResult(result);
        }
    }
}
