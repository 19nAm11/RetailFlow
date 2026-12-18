using System.Net;
using System.Text.Json;
using RetailFlow.Application.Access;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Persistence.Entities;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class ProductApiTests
{
    [Theory]
    [InlineData(true, "Insulated stainless steel")]
    [InlineData(false, null)]
    public Task AdminReadsProductMasterDataForAValidId(bool active, string? description) => RunAsync(async (db, api, ct) =>
    {
        var createdAt = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var updatedAt = createdAt.AddDays(1);
        var product = new Product(Guid.NewGuid(), "RF-MUG", "Travel mug", description, 23.00m, createdAt);
        product.SetUnitPrice(21.49m, updatedAt);
        product.SetActive(active, updatedAt);
        var first = new Store(Guid.NewGuid(), "DETAIL-N", "North Store", "Tampa", null, "US", createdAt);
        var second = new Store(Guid.NewGuid(), "DETAIL-S", "South Store", "Tampa", null, "US", createdAt);
        db.AddRange(product, new Product(Guid.NewGuid(), "RF-OTHER", "Other product", null, 1m, createdAt), first, second);
        db.Inventory.AddRange(
            new InventoryBalance(first.Id, product.Id, updatedAt.AddDays(1), onHand: 11, reserved: 2, reorderThreshold: 4),
            new InventoryBalance(second.Id, product.Id, updatedAt.AddDays(2), onHand: 5, reserved: 1, reorderThreshold: 3));
        await db.SaveChangesAsync(ct);

        using var response = await api.SendAsync(HttpMethod.Get, $"{Products}/{product.Id}", null, api.Token("admin"), ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var body = json.RootElement;
        Assert.Equal(new[] { "createdAt", "currency", "description", "id", "isActive", "name", "sku", "unitPrice", "updatedAt" },
            body.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal(product.Id, body.GetProperty("id").GetGuid());
        Assert.Equal("RF-MUG", body.GetProperty("sku").GetString());
        Assert.Equal("Travel mug", body.GetProperty("name").GetString());
        Assert.Equal(description, body.GetProperty("description").GetString());
        Assert.Equal(21.49m, body.GetProperty("unitPrice").GetDecimal());
        Assert.Equal("USD", body.GetProperty("currency").GetString());
        Assert.Equal(active, body.GetProperty("isActive").GetBoolean());
        Assert.Equal(createdAt, body.GetProperty("createdAt").GetDateTime());
        Assert.Equal(updatedAt, body.GetProperty("updatedAt").GetDateTime());
        Assert.Equal(DateTimeKind.Utc, body.GetProperty("createdAt").GetDateTime().Kind);
        Assert.Equal(DateTimeKind.Utc, body.GetProperty("updatedAt").GetDateTime().Kind);
    });

    [Fact]
    public Task AdminReceivesNotFoundForAMissingProductId() => RunAsync(async (db, api, ct) =>
    {
        db.Products.Add(ListProduct("KNOWN", "Known product"));
        await db.SaveChangesAsync(ct);

        using var response = await api.SendAsync(HttpMethod.Get, $"{Products}/{Guid.NewGuid()}", null, api.Token("admin"), ct);
        using var problem = await AssertProblemAsync(response, HttpStatusCode.NotFound, "not-found", ct);
        Assert.Equal(404, problem.RootElement.GetProperty("status").GetInt32());
    });

    [Fact]
    public Task ProductDetailRequiresAnEnabledAdminWithMfaBeforeLookingUpTheId() => RunAsync(async (db, api, ct) =>
    {
        var timestamp = DateTime.UtcNow;
        var store = new Store(Guid.NewGuid(), "DETAIL", "Detail Store", "Tampa", null, "US", timestamp);
        var product = ListProduct("KNOWN", "Known product");
        var viewer = Account("catalog-viewer");
        var manager = Account("catalog-manager");
        var disabled = Account("disabled-admin", isAdmin: true);
        disabled.DisabledAt = disabled.CreatedAt;
        db.AddRange(store, product, viewer, manager, disabled);
        db.StoreMemberships.AddRange(
            new StoreMembership { UserId = viewer.Id, StoreId = store.Id, Role = StoreRoles.Viewer, GrantedAt = timestamp },
            new StoreMembership { UserId = manager.Id, StoreId = store.Id, Role = StoreRoles.Manager, GrantedAt = timestamp });
        await db.SaveChangesAsync(ct);

        var viewerToken = api.Token(viewer.IdentitySubject);
        using var scopedInventory = await api.SendAsync(HttpMethod.Get, $"/api/v1/stores/{store.Id}/inventory/{product.Id}", null, viewerToken, ct);
        Assert.Equal(HttpStatusCode.OK, scopedInventory.StatusCode);

        var known = $"{Products}/{product.Id}";
        using var anonymous = await api.SendAsync(HttpMethod.Get, known, null, null, ct);
        using var unsignedProblem = await AssertProblemAsync(anonymous, HttpStatusCode.Unauthorized, "authentication-required", ct);

        foreach (var token in new[] { viewerToken, api.Token(manager.IdentitySubject), api.Token(disabled.IdentitySubject), api.Token("admin", mfa: false) })
        {
            using var denied = await api.SendAsync(HttpMethod.Get, known, null, token, ct);
            using var deniedProblem = await AssertProblemAsync(denied, HttpStatusCode.Forbidden, "forbidden", ct);
        }

        using var missing = await api.SendAsync(HttpMethod.Get, $"{Products}/{Guid.NewGuid()}", null, viewerToken, ct);
        using var missingProblem = await AssertProblemAsync(missing, HttpStatusCode.Forbidden, "forbidden", ct);
    });
}
