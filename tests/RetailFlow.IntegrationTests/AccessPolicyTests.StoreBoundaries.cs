using System.Net;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Application.Access;
using RetailFlow.Domain.Inventory;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("viewer")]
    [InlineData("revoked")]
    public Task AdminCannotAssignTheirOwnOperationalRole(string? previous) => RunAsync(async (db, api, ct) =>
    {
        var (storeId, _) = await SeedOrderCreationAsync(db, ct);
        var store = await db.Stores.SingleAsync(ct);
        var admin = User("access-admin", isAdmin: true);
        var approver = User("access-approver", isAdmin: true);
        db.AddRange(admin, approver);
        if (previous is not null)
        {
            var grant = Membership(admin, store, previous == "revoked" ? StoreRoles.Manager : StoreRoles.Viewer);
            if (previous == "revoked")
            {
                grant.RevokedAt = CreatedAt.AddSeconds(1);
            }
            db.StoreMemberships.Add(grant);
        }
        await db.SaveChangesAsync(ct);
        var token = api.Token(admin.IdentitySubject, mfa: true);
        var path = $"{UserCollection}/{admin.Id}/store-memberships/{storeId}";
        var before = await PermissionStateAsync(db, ct);
        foreach (var role in new[] { StoreRoles.Manager, StoreRoles.Associate, StoreRoles.Viewer })
        {
            using var self = await api.SendAsync(HttpMethod.Put, path, token, ct, new { role });
            await AssertDeniedAsync(self, HttpStatusCode.Forbidden, ct);
        }
        using var denied = await SubmitOrderAsync(api, storeId, token, ct, "requires-assignment");
        await AssertDeniedAsync(denied, HttpStatusCode.Forbidden, ct);
        Assert.Equal(before, await PermissionStateAsync(db, ct));

        using var assigned = await api.SendAsync(HttpMethod.Put, path, api.Token(approver.IdentitySubject, mfa: true),
            ct, new { role = StoreRoles.Associate });
        await HttpContract.SuccessAsync(assigned, previous is null ? HttpStatusCode.Created : HttpStatusCode.OK, ct);
        var entry = await db.AccessAudit.AsNoTracking().SingleAsync(ct);
        Assert.Equal((approver.Id, admin.Id, storeId), (entry.ActorUserId, entry.TargetUserId, entry.StoreId));
        using var created = await SubmitOrderAsync(api, storeId, token, ct, "requires-assignment");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
    });

    [Fact]
    public Task StoreRoleChangesApplyToEveryScopedOperationWithoutBorrowingAnotherGrant() => RunAsync(async (db, api, ct) =>
    {
        var (target, admin) = await SeedContractAsync(db, api, ct);
        var retained = await db.Stores.SingleAsync(s => s.Id != target, ct);
        var actor = await db.UserAccounts.SingleAsync(u => u.IdentitySubject == "order-associate");
        db.AddRange(Membership(actor, retained, StoreRoles.Manager),
            new InventoryBalance(retained.Id, OrderFirstProduct, CreatedAt, onHand: 40),
            new InventoryBalance(retained.Id, OrderLastProduct, CreatedAt, onHand: 40));
        await db.SaveChangesAsync(ct);
        var token = api.Token(actor.IdentitySubject, mfa: true);
        var membership = $"{UserCollection}/{actor.Id}/store-memberships/{target}";
        var access = new ContractClient(api, admin, ct);
        await access.SendOkAsync(HttpMethod.Put, membership, new { role = StoreRoles.Manager }, WireDto.Grant);
        using var order = await SubmitOrderAsync(api, target, token, ct, "target-order");
        Assert.Equal(HttpStatusCode.Created, order.StatusCode);
        var orderId = await ReadOrderIdAsync(order, ct);
        using var other = await SubmitOrderAsync(api, retained.Id, token, ct, "retained-order");
        Assert.Equal(HttpStatusCode.Created, other.StatusCode);
        var movementId = await db.InventoryMovements.Where(m => m.OrderId == orderId && m.ProductId == OrderFirstProduct)
            .Select(m => m.Id).SingleAsync(ct);

        await access.SendOkAsync(HttpMethod.Put, membership, new { role = StoreRoles.Viewer }, WireDto.Grant);
        await CheckTargetAsync(Principal.Viewer);
        await CheckDirectoryScopeAsync(api, token, [target, retained.Id], ct);

        using var revoked = await api.SendAsync(HttpMethod.Delete, membership, admin, ct);
        await HttpContract.SuccessAsync(revoked, HttpStatusCode.NoContent, ct);
        await CheckTargetAsync(Principal.OtherManager);
        await CheckDirectoryScopeAsync(api, token, [retained.Id], ct);
        await CheckMixedStoresAsync(api, token, retained.Id, target, orderId, ct);

        // A visible parent cannot make a foreign child visible, even when both stores stock the same SKU.
        using var movement = await api.SendAsync(HttpMethod.Get,
            $"{StoreCollection}/{retained.Id}/inventory-movements/{movementId}", token, ct);
        await AssertDeniedAsync(movement, HttpStatusCode.NotFound, ct);
        using var history = await api.SendAsync(HttpMethod.Get,
            $"{MovementHistoryRoute}?storeId={retained.Id}&orderId={orderId}", token, ct);
        var page = await HttpContract.SuccessAsync(history, HttpStatusCode.OK, ct);
        Assert.Empty(page.GetProperty("items").EnumerateArray());
        using var operations = await api.SendAsync(HttpMethod.Get, $"/api/v1/analytics/operations?storeIds={retained.Id}", token, ct);
        var dashboard = await HttpContract.SuccessAsync(operations, HttpStatusCode.OK, ct);
        Assert.Equal(1, dashboard.GetProperty("activeReservations").GetInt32());
        Assert.Empty(dashboard.GetProperty("lowStock").EnumerateArray());

        // The same token still authorizes real work at the other store.
        using var received = await api.SendAsync(HttpMethod.Post, AdjustmentsRoute, token, ct,
            new { storeId = retained.Id, productId = OrderFirstProduct, kind = "receipt", quantityDelta = 1, reason = "Delivery" });
        var receipt = await HttpContract.SuccessAsync(received, HttpStatusCode.Created, ct);
        Assert.Equal(retained.Id, receipt.GetProperty("storeId").GetGuid());

        async Task CheckTargetAsync(Principal effective)
        {
            var snapshot = await PermissionStateAsync(db, ct);
            foreach (var request in PermissionRequests(target).Where(r => r.Required is not (Permission.Invitation or Permission.Account)))
            {
                var op = ApiOperation.All.Single(o => o.Key == request.Key);
                var expected = ExpectedPermission(effective, request.Required, request.Success ?? op.Status);
                var path = ContractPath(op, target, orderId, movementId) + request.Query;
                using var response = await api.SendAsync(new HttpMethod(op.Method), path, token, ct, request.Body,
                    request.Required == Permission.OrderWrite ? "new-order" : null);
                if (expected == HttpStatusCode.OK)
                {
                    await HttpContract.SuccessAsync(response, expected, ct);
                }
                else
                {
                    await AssertDeniedAsync(response, expected, ct);
                }
            }

            // Previously successful idempotency keys and legacy hints must not restore lost permissions.
            using var replay = await SubmitOrderAsync(api, target, token, ct, "target-order");
            await AssertDeniedAsync(replay, HttpStatusCode.Forbidden, ct);
            foreach (var route in new[] { ConfirmRoute(orderId), CancelRoute(orderId) })
            {
                using var hinted = await api.SendAsync(HttpMethod.Post, $"{route}?storeId={retained.Id}", token, ct);
                await AssertDeniedAsync(hinted, effective == Principal.Viewer ? HttpStatusCode.Forbidden : HttpStatusCode.NotFound, ct);
            }
            Assert.Equal(snapshot, await PermissionStateAsync(db, ct));
        }
    });

    [Fact]
    public Task ConflictingStoreSelectorsCannotRedirectAuthorizedWrites() => RunAsync(async (db, api, ct) =>
    {
        var (storeId, token) = await SeedContractAsync(db, api, ct);
        var other = await db.Stores.Where(s => s.Id != storeId).Select(s => s.Id).SingleAsync(ct);
        var member = await db.UserAccounts.Where(u => u.IdentitySubject == "order-associate").Select(u => u.Id).SingleAsync(ct);
        var snapshot = await PermissionStateAsync(db, ct);
        var http = new ContractClient(api, token, ct);
        await http.ErrorAsync(HttpMethod.Put, $"{UserCollection}/{member}/store-memberships/{storeId}",
            HttpStatusCode.BadRequest, "validation-failed", new { role = StoreRoles.Manager, storeId = other });
        await http.ErrorAsync(HttpMethod.Patch, $"{InventoryDetailPath(storeId, OrderFirstProduct)}/reorder-threshold",
            HttpStatusCode.BadRequest, "validation-failed", new { reorderThreshold = 50, storeId = other });
        await http.ErrorAsync(HttpMethod.Post, $"{AdjustmentsRoute}?storeId={storeId}", HttpStatusCode.BadRequest,
            "validation-failed", new { storeId = other, productId = OrderFirstProduct, kind = "receipt", quantityDelta = 2, reason = "Delivery" });
        await http.ErrorAsync(HttpMethod.Post, OrdersRoute, HttpStatusCode.BadRequest, "validation-failed",
            new { storeId, items = new[] { new { productId = OrderFirstProduct, quantity = 1, storeId = other } } }, "ambiguous-cart");
        Assert.Equal(snapshot, await PermissionStateAsync(db, ct));
    });
}
