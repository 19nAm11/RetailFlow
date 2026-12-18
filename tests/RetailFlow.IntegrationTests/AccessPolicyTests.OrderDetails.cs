using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Application.Access;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    private const string OrdersRoute = "/api/v1/orders";

    [Theory]
    [InlineData(OrderStatus.Reserved, "reserved")]
    [InlineData(OrderStatus.Confirmed, "confirmed")]
    [InlineData(OrderStatus.Cancelled, "cancelled")]
    [InlineData(OrderStatus.Expired, "expired")]
    public Task OrderDetailReturnsEveryStatusAndTheOriginalPrices(OrderStatus status, string expectedStatus) => RunAsync(async (db, api, ct) =>
    {
        var (storeId, subject) = await SeedOrderCreationAsync(db, ct);
        var store = await db.Stores.SingleAsync(row => row.Id == storeId, ct);
        var viewer = User("order-viewer");
        db.AddRange(viewer, Membership(viewer, store, StoreRoles.Viewer));
        await db.SaveChangesAsync(ct);
        using var created = await SubmitOrderAsync(api, storeId, api.Token(subject), ct, key: "order-detail-history");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        db.ChangeTracker.Clear();
        var order = await db.Orders.SingleAsync(ct);
        var closedAt = status == OrderStatus.Expired ? order.ExpiresAtUtc : order.CreatedAtUtc.AddMinutes(1);
        InventoryMovementKind? movementKind = null;
        if (status != OrderStatus.Reserved)
        {
            var changed = status switch
            {
                OrderStatus.Confirmed => order.Confirm(order.CreatedByUserId, closedAt, out movementKind),
                OrderStatus.Cancelled => order.Cancel(order.CreatedByUserId, closedAt, out movementKind),
                OrderStatus.Expired => order.Expire(closedAt, out movementKind),
                _ => throw new ArgumentOutOfRangeException(nameof(status))
            };
            Assert.True(changed);
            var balances = await db.Inventory.ToDictionaryAsync(balance => balance.ProductId, ct);
            foreach (var item in order.Items)
            {
                balances[item.ProductId].ApplyMovement(Guid.NewGuid(), movementKind!.Value, item.Quantity, null,
                    Guid.NewGuid(), closedAt, order.ClosedByUserId, status == OrderStatus.Expired ? "test-expiry" : null);
            }
        }

        var products = await db.Products.ToListAsync(ct);
        foreach (var product in products)
        {
            product.SetUnitPrice(99m, closedAt);
            product.SetActive(false, closedAt);
        }

        await db.SaveChangesAsync(ct);

        using var response = await api.SendAsync(HttpMethod.Get, $"{OrdersRoute}/{order.Id:D}", api.Token(viewer.IdentitySubject), ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var body = document.RootElement;
        Assert.Equal(order.Id, body.GetProperty("id").GetGuid());
        Assert.Equal(storeId, body.GetProperty("storeId").GetGuid());
        Assert.Equal(expectedStatus, body.GetProperty("status").GetString());
        Assert.Equal("USD", body.GetProperty("currency").GetString());
        Assert.Equal(18.75m, body.GetProperty("totalAmount").GetDecimal());
        Assert.Equal(order.CreatedAtUtc, body.GetProperty("createdAt").GetDateTime());
        Assert.Equal(order.ExpiresAtUtc, body.GetProperty("expiresAt").GetDateTime());
        if (status == OrderStatus.Reserved)
        {
            Assert.Equal(JsonValueKind.Null, body.GetProperty("closedAt").ValueKind);
        }
        else
        {
            Assert.Equal(closedAt, body.GetProperty("closedAt").GetDateTime());
        }

        Assert.Equal(new[] { (OrderFirstProduct, "FIRST", 2, 2.25m, 4.50m), (OrderLastProduct, "LAST", 3, 4.75m, 14.25m) },
            body.GetProperty("items").EnumerateArray().Select(item =>
                (item.GetProperty("productId").GetGuid(), Assert.IsType<string>(item.GetProperty("sku").GetString()), item.GetProperty("quantity").GetInt32(),
                    item.GetProperty("unitPrice").GetDecimal(), item.GetProperty("lineTotal").GetDecimal())));
    });

    [Fact]
    public Task OrderDetailHidesMissingIdsAndOrdersFromAnotherStore() => RunAsync(async (db, api, ct) =>
    {
        var data = await SeedStoreResourcesAsync(db, ct);
        var token = api.Token(data.Staff.IdentitySubject);
        using var own = await api.SendAsync(HttpMethod.Get, $"{OrdersRoute}/{data.NorthOrder.Id:D}", token, ct);
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        using var unauthenticated = await api.SendAsync(HttpMethod.Get, $"{OrdersRoute}/{data.NorthOrder.Id:D}", null, ct);
        await AssertContractProblemAsync(unauthenticated, HttpStatusCode.Unauthorized, ct);

        foreach (var id in new[] { Guid.NewGuid().ToString("D"), Guid.Empty.ToString("D"), "not-a-guid",
                     $"{data.SouthOrder.Id:D}?storeId={data.North.Id:D}" })
        {
            using var denied = await api.SendAsync(HttpMethod.Get, $"{OrdersRoute}/{id}", token, ct);
            await AssertContractProblemAsync(denied, HttpStatusCode.NotFound, ct);
            using var problem = JsonDocument.Parse(await denied.Content.ReadAsStringAsync(ct));
            Assert.False(problem.RootElement.TryGetProperty("storeId", out _));
        }
    });

    [Fact]
    public Task OrderDetailUsesCurrentStoreAccessAndAllowsMfaAdminHistory() => RunAsync(async (db, api, ct) =>
    {
        var data = await SeedStoreResourcesAsync(db, ct);
        var admin = User("order-admin", isAdmin: true);
        db.UserAccounts.Add(admin);
        data.North.SetActive(false, CreatedAt.AddMinutes(1));
        await db.SaveChangesAsync(ct);

        var path = $"{OrdersRoute}/{data.NorthOrder.Id:D}";
        var staffToken = api.Token(data.Staff.IdentitySubject);
        using var staffInactive = await api.SendAsync(HttpMethod.Get, path, staffToken, ct);
        await AssertContractProblemAsync(staffInactive, HttpStatusCode.NotFound, ct);
        using var adminWithoutMfa = await api.SendAsync(HttpMethod.Get, path, api.Token(admin.IdentitySubject), ct);
        await AssertContractProblemAsync(adminWithoutMfa, HttpStatusCode.NotFound, ct);
        using var adminWithMfa = await api.SendAsync(HttpMethod.Get, path, api.Token(admin.IdentitySubject, mfa: true), ct);
        Assert.Equal(HttpStatusCode.OK, adminWithMfa.StatusCode);

        data.North.SetActive(true, CreatedAt.AddMinutes(2));
        await db.SaveChangesAsync(ct);
        using var staffActive = await api.SendAsync(HttpMethod.Get, path, staffToken, ct);
        Assert.Equal(HttpStatusCode.OK, staffActive.StatusCode);
        var membership = await db.StoreMemberships.SingleAsync(row => row.StoreId == data.North.Id && row.UserId == data.Staff.Id, ct);
        membership.RevokedAt = CreatedAt.AddMinutes(3);
        await db.SaveChangesAsync(ct);
        using var staffRevoked = await api.SendAsync(HttpMethod.Get, path, staffToken, ct);
        await AssertContractProblemAsync(staffRevoked, HttpStatusCode.NotFound, ct);
    });
}
