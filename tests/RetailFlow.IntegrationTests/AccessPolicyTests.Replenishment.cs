using System.Net;
using RetailFlow.Domain.Inventory;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    private const string ReplenishmentRoute = "/api/v1/inventory/replenishment";

    [Fact]
    public Task ReplenishmentDistinguishesMissingAndReservedStock() => RunAsync(async (db, api, ct) =>
    {
        var fixture = await SeedInventoryAsync(db, ct);
        var scenarios = new (string Sku, int OnHand, int Reserved, int Threshold)[]
        {
            ("REORDER-A", 3, 0, 5),
            ("REORDER-B", 3, 2, 5),
            ("REORDER-C", 10, 8, 5),
            ("REORDER-D", 0, 0, 5),
            ("REORDER-E", 8, 3, 5),
            ("REORDER-F", 0, 0, 0),
            ("REORDER-G", 9, 3, 5)
        };
        foreach (var (sku, onHand, reserved, threshold) in scenarios)
        {
            var product = InventoryProduct(sku, sku);
            db.AddRange(product, new InventoryBalance(fixture.Store.Id, product.Id, CreatedAt,
                onHand: onHand, reserved: reserved, reorderThreshold: threshold));
        }
        db.Inventory.Add(new InventoryBalance(fixture.OtherStore.Id, fixture.Product.Id, CreatedAt, reorderThreshold: 9));
        await db.SaveChangesAsync(ct);

        var token = api.Token(fixture.Viewer.IdentitySubject);
        var path = $"{ReplenishmentRoute}?storeId={fixture.Store.Id}&limit=2";
        var first = await ReadInventoryPageAsync(api, path, token, ct);
        var next = await ReadInventoryPageAsync(api, InventoryNextPage(path, first.Cursor), token, ct);
        Assert.Null(next.Cursor);
        var rows = first.Items.Concat(next.Items).ToArray();
        Assert.Equal(new[] { "REORDER-A", "REORDER-B", "REORDER-C", "REORDER-D" }, InventorySkus(rows));
        Assert.All(rows, item => Assert.Equal(fixture.Store.Id, item.GetProperty("storeId").GetGuid()));
        Assert.Equal(new[] { (2, 2, 0, 2), (4, 2, 2, 2), (3, 0, 3, 0), (5, 5, 0, 5) }, rows.Select(item => (
            item.GetProperty("availableShortfall").GetInt32(), item.GetProperty("physicalShortfall").GetInt32(),
            item.GetProperty("reservationShortfall").GetInt32(), item.GetProperty("suggestedReplenishment").GetInt32())));

        using var otherListCursor = await api.SendAsync(HttpMethod.Get,
            InventoryNextPage($"{LowStockRoute}?storeId={fixture.Store.Id}&limit=2", first.Cursor), token, ct);
        await AssertContractProblemAsync(otherListCursor, HttpStatusCode.BadRequest, ct, "invalid-cursor");
        Assert.Empty((await ReadInventoryPageAsync(api, $"{path}&sku=REORDER-E", token, ct)).Items);
    });

    [Fact]
    public Task ReplenishmentRequiresStoreRead() => RunAsync(async (db, api, ct) =>
    {
        var fixture = await SeedInventoryAsync(db, ct);
        var token = api.Token(fixture.Viewer.IdentitySubject);
        using var anonymous = await api.SendAsync(HttpMethod.Get, $"{ReplenishmentRoute}?storeId={fixture.Store.Id}", null, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var denied = await api.SendAsync(HttpMethod.Get, $"{ReplenishmentRoute}?storeId={fixture.OtherStore.Id}", token, ct);
        await AssertForbiddenAsync(denied, ct);
        var empty = await ReadInventoryPageAsync(api, $"{ReplenishmentRoute}?storeId={fixture.Store.Id}", token, ct);
        Assert.Empty(empty.Items);
        Assert.Null(empty.Cursor);
    });
}
