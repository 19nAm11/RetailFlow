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
    public Task InventoryDetailDistinguishesRecordedZeroFromAnUninitializedBalance() => RunAsync(async (db, api, ct) =>
    {
        var data = await SeedStoreResourcesAsync(db, ct);
        var recorded = new Product(Guid.NewGuid(), "STOCK-EMPTY", "Empty stock", null, 1m, CreatedAt);
        var uninitialized = new Product(Guid.NewGuid(), "STOCK-SOUTH", "Stocked elsewhere", null, 1m, CreatedAt);
        db.AddRange(recorded, uninitialized, new InventoryBalance(data.North.Id, recorded.Id, CreatedAt),
            new InventoryBalance(data.South.Id, uninitialized.Id, CreatedAt, onHand: 20, reserved: 2));
        await db.SaveChangesAsync(ct);
        var token = api.Token(data.Staff.IdentitySubject);

        await CheckBalanceAsync(data.Product, (6, 1, 5), CreatedAt);
        await CheckBalanceAsync(recorded, (0, 0, 0), CreatedAt);
        await CheckBalanceAsync(uninitialized, (0, 0, 0), null);
        Assert.False(await db.Inventory.AnyAsync(balance => balance.StoreId == data.North.Id && balance.ProductId == uninitialized.Id, ct));

        async Task CheckBalanceAsync(Product product, (int OnHand, int Reserved, int Available) quantities, DateTime? updatedAt)
        {
            var path = InventoryDetailPath(data.North.Id, product.Id);
            using var response = await api.SendAsync(HttpMethod.Get, path, token, ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var balance = body.RootElement;
            Assert.Equal((data.North.Id, product.Id, product.Sku),
                (balance.GetProperty("storeId").GetGuid(), balance.GetProperty("productId").GetGuid(), balance.GetProperty("sku").GetString()));
            Assert.Equal(quantities, InventoryQuantities(balance));
            var timestamp = balance.GetProperty("updatedAt");
            Assert.Equal(updatedAt, timestamp.ValueKind == JsonValueKind.Null ? (DateTime?)null : timestamp.GetDateTime());

            using var legacy = await api.SendAsync(HttpMethod.Get, $"{StoreCollection}/{data.North.Id}/inventory/{product.Id}", token, ct);
            Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
            using var legacyBody = JsonDocument.Parse(await legacy.Content.ReadAsStringAsync(ct));
            Assert.True(JsonElement.DeepEquals(balance, legacyBody.RootElement));
        }
    });

    [Fact]
    public Task InventoryDetailRejectsInvalidIdsAndCrossStoreAccess() => RunAsync(async (db, api, ct) =>
    {
        var data = await SeedStoreResourcesAsync(db, ct);
        var token = api.Token(data.Staff.IdentitySubject);
        var unknown = Guid.NewGuid();
        var authorized = InventoryDetailPath(data.North.Id, data.Product.Id);

        using var anonymous = await api.SendAsync(HttpMethod.Get, authorized, null, ct);
        await AssertContractProblemAsync(anonymous, HttpStatusCode.Unauthorized, ct);

        foreach (var path in new[] { InventoryDetailPath(data.North.Id, unknown), InventoryDetailPath(data.North.Id, Guid.Empty),
                     $"/api/v1/inventory/{data.North.Id}/bad", $"/api/v1/inventory/bad/{data.Product.Id}" })
        {
            using var response = await api.SendAsync(HttpMethod.Get, path, token, ct);
            await AssertContractProblemAsync(response, HttpStatusCode.NotFound, ct);
        }

        foreach (var path in new[] { InventoryDetailPath(data.South.Id, data.Product.Id), InventoryDetailPath(data.South.Id, unknown),
                     InventoryDetailPath(unknown, data.Product.Id), InventoryDetailPath(Guid.Empty, data.Product.Id),
                     $"{InventoryDetailPath(data.South.Id, data.Product.Id)}?storeId={data.North.Id}" })
        {
            using var response = await api.SendAsync(HttpMethod.Get, path, token, ct);
            await AssertContractProblemAsync(response, HttpStatusCode.Forbidden, ct);
        }
    });

    private static string InventoryDetailPath(Guid storeId, Guid productId) => $"/api/v1/inventory/{storeId}/{productId}";
}
