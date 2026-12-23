using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Application.Access;
using RetailFlow.Domain.Inventory;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Infrastructure.Persistence.Entities;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    public enum Principal
    {
        Missing, WrongAudience, Unknown, Disabled, Pending, Unassigned, AdminWithoutMfa,
        Admin, Manager, Associate, Viewer, OtherManager, OtherAssociate, OtherViewer
    }

    private enum Permission
    {
        Invitation, Account, Administration, Read, Audit, InventoryWrite, OrderWrite, OrderById, CloseOrder
    }

    // Independent of StoreRoles.GetPermissions and the API's authorization handlers.
    private static HttpStatusCode ExpectedPermission(Principal actor, Permission required, int success)
    {
        if (actor is Principal.Missing or Principal.WrongAudience)
        {
            return HttpStatusCode.Unauthorized;
        }
        if (actor is Principal.Disabled or Principal.Unknown or Principal.Pending)
        {
            return HttpStatusCode.Forbidden;
        }

        var reads = actor is Principal.Admin or Principal.Manager or Principal.Associate or Principal.Viewer;
        if (!reads && required is Permission.OrderById or Permission.CloseOrder)
        {
            return HttpStatusCode.NotFound;
        }

        var allowed = required switch
        {
            Permission.Invitation => false, // These identities do not hold an invitation.
            Permission.Account => true,
            Permission.Administration => actor is Principal.Admin,
            Permission.Read or Permission.OrderById => reads,
            Permission.Audit => actor is Principal.Admin or Principal.Manager,
            Permission.InventoryWrite => actor is Principal.Manager,
            Permission.OrderWrite or Permission.CloseOrder => actor is Principal.Manager or Principal.Associate,
            _ => throw new ArgumentOutOfRangeException(nameof(required))
        };
        return allowed ? (HttpStatusCode)success : HttpStatusCode.Forbidden;
    }

    [Theory]
    [InlineData(Principal.Missing)]
    [InlineData(Principal.WrongAudience)]
    [InlineData(Principal.Unknown)]
    [InlineData(Principal.Disabled)]
    [InlineData(Principal.Pending)]
    [InlineData(Principal.Unassigned)]
    [InlineData(Principal.AdminWithoutMfa)]
    [InlineData(Principal.Admin)]
    [InlineData(Principal.Manager)]
    [InlineData(Principal.Associate)]
    [InlineData(Principal.Viewer)]
    [InlineData(Principal.OtherManager)]
    [InlineData(Principal.OtherAssociate)]
    [InlineData(Principal.OtherViewer)]
    public Task PermissionMatrixCoversEveryProtectedOperation(Principal actor) => RunAsync(async (db, api, ct) =>
    {
        var (storeId, creator) = await SeedOrderCreationAsync(db, ct);
        var target = await db.Stores.SingleAsync(ct);
        var other = MakeStore("OTHER");
        var author = await db.UserAccounts.SingleAsync(ct);
        db.AddRange(other, Membership(author, other, StoreRoles.Associate),
            new InventoryBalance(other.Id, OrderFirstProduct, CreatedAt, onHand: 10),
            new InventoryBalance(other.Id, OrderLastProduct, CreatedAt, onHand: 10));

        var user = User("matrix-actor", isAdmin: actor is Principal.Admin or Principal.AdminWithoutMfa
            or Principal.Disabled or Principal.WrongAudience, disabled: actor == Principal.Disabled);
        if (actor is not (Principal.Missing or Principal.Unknown))
        {
            db.UserAccounts.Add(user);
        }
        if (actor == Principal.Pending)
        {
            db.PendingAccess.Add(new PendingAccess { UserId = user.Id });
        }
        var outside = actor is Principal.OtherManager or Principal.OtherAssociate or Principal.OtherViewer;
        var role = actor switch
        {
            Principal.Manager or Principal.OtherManager or Principal.Disabled or Principal.WrongAudience => StoreRoles.Manager,
            Principal.Associate or Principal.OtherAssociate => StoreRoles.Associate,
            Principal.Viewer or Principal.OtherViewer => StoreRoles.Viewer,
            _ => null
        };
        if (role is not null)
        {
            db.StoreMemberships.Add(Membership(user, outside ? other : target, role));
        }
        await db.SaveChangesAsync(ct);

        // Reserve real stock so that order transitions and movement lookups have valid targets.
        async Task<Guid> ReserveAsync(Guid store, string key)
        {
            using var response = await SubmitOrderAsync(api, store, api.Token(creator), ct, key);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return await ReadOrderIdAsync(response, ct);
        }

        var first = await ReserveAsync(storeId, "confirm");
        var second = await ReserveAsync(storeId, "cancel");
        var otherOrder = await ReserveAsync(other.Id, "other");
        var movement = await db.InventoryMovements.Where(m => m.OrderId == first && m.ProductId == OrderFirstProduct)
            .Select(m => m.Id).SingleAsync(ct);

        var token = actor switch
        {
            Principal.Missing => null,
            Principal.WrongAudience => api.Token(user.IdentitySubject, mfa: true, audience: "different-api"),
            _ => api.Token(user.IdentitySubject, mfa: actor != Principal.AdminWithoutMfa)
        };

        var operations = ApiOperation.All.Where(op => op.Policy is not null).ToDictionary(op => op.Key);
        var cases = PermissionRequests(storeId);
        Assert.Equal(operations.Keys.Order(), cases.Select(c => c.Key).Order());
        var before = await PermissionStateAsync(db, ct);
        var allowed = new List<(PermissionRequest Request, HttpStatusCode Status)>();
        var correction = new PermissionRequest("POST /api/v1/inventory/adjustments", Permission.InventoryWrite,
            new { storeId, productId = OrderFirstProduct, kind = "correction", quantityDelta = -1, reasonCode = "COUNT_LOSS" });
        foreach (var request in cases.Append(correction))
        {
            var op = operations[request.Key];
            Assert.Equal(op.JsonBody, request.Body is not null);
            var status = ExpectedPermission(actor, request.Required, request.Success ?? op.Status);
            if ((int)status < 400)
            {
                allowed.Add((request, status));
                continue;
            }
            using var response = await SendAsync(request);
            await AssertDeniedAsync(response, status, ct);
        }

        if (actor is Principal.Manager or Principal.Associate or Principal.Viewer || outside)
        {
            await CheckMixedStoresAsync(api, token!, outside ? other.Id : storeId, outside ? storeId : other.Id,
                outside ? first : otherOrder, ct);
        }
        Assert.Equal(before, await PermissionStateAsync(db, ct));

        // Inspect visibility before any approved commands alter the fixtures.
        if (allowed.Count > 0)
        {
            Guid[] visible = actor == Principal.Admin ? [storeId, other.Id] : role is null ? [] : [outside ? other.Id : storeId];
            await CheckDirectoryScopeAsync(api, token!, visible, ct);
        }
        foreach (var (request, status) in allowed)
        {
            using var response = await SendAsync(request);
            var result = await HttpContract.SuccessAsync(response, status, ct);
            if (request.Key == "GET /api/v1/users/me")
            {
                Assert.Equal(user.Id, result.GetProperty("id").GetGuid());
                Assert.Equal(actor == Principal.Admin, result.GetProperty("isAdmin").GetBoolean());
                string[] global = actor == Principal.Admin ? ["inventoryAuditRead", "storeRead"] : [];
                Assert.Equal(global, result.GetProperty("globalStorePermissions").EnumerateArray().Select(p => p.GetString()).Order());
                var memberships = result.GetProperty("memberships").EnumerateArray();
                if (role is null)
                {
                    Assert.Empty(memberships);
                }
                else
                {
                    var grant = Assert.Single(memberships);
                    Assert.Equal(outside ? other.Id : storeId, grant.GetProperty("storeId").GetGuid());
                    Assert.Equal(role, grant.GetProperty("role").GetString());
                    string[] expected = role switch
                    {
                        StoreRoles.Manager => ["inventoryAuditRead", "inventoryWrite", "orderWrite", "storeRead"],
                        StoreRoles.Associate => ["orderWrite", "storeRead"],
                        StoreRoles.Viewer => ["storeRead"],
                        _ => throw new InvalidOperationException("Unexpected fixture role.")
                    };
                    Assert.Equal(expected, grant.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()).Order());
                }
            }
        }

        Task<HttpResponseMessage> SendAsync(PermissionRequest request)
        {
            var op = operations[request.Key];
            var order = op.Path.EndsWith("/cancel", StringComparison.Ordinal) ? second : first;
            var path = ContractPath(op, storeId, order, movement) + request.Query;
            return api.SendAsync(new HttpMethod(op.Method), path, token, ct, request.Body,
                request.Key == "POST /api/v1/orders" ? "matrix-create" : null);
        }
    });

    private sealed record PermissionRequest(string Key, Permission Required, object? Body = null, string Query = "", int? Success = null);

    private static PermissionRequest[] PermissionRequests(Guid storeId)
    {
        var store = $"?storeId={storeId}";
        return
        [
            new("POST /api/v1/users/onboarding", Permission.Invitation),
            new("GET /api/v1/users/me", Permission.Account),
            new("GET /api/v1/admin/users", Permission.Administration),
            new("GET /api/v1/admin/users/{userId}", Permission.Administration),
            new("GET /api/v1/admin/users/{userId}/store-memberships/{storeId}", Permission.Administration),
            new("GET /api/v1/stores", Permission.Account),
            new("GET /api/v1/stores/{storeId}", Permission.Read),
            new("GET /api/v1/products", Permission.Administration),
            new("GET /api/v1/products/{productId}", Permission.Administration),
            new("GET /api/v1/stores/{storeId}/products", Permission.Read),
            new("GET /api/v1/stores/{storeId}/products/{productId}", Permission.Read),
            new("GET /api/v1/stores/{storeId}/inventory", Permission.Read),
            new("GET /api/v1/stores/{storeId}/inventory/{productId}", Permission.Read),
            new("GET /api/v1/inventory/{storeId}/{productId}", Permission.Read),
            new("GET /api/v1/inventory/low-stock", Permission.Read, Query: store),
            new("GET /api/v1/inventory/replenishment", Permission.Read, Query: store),
            new("GET /api/v1/inventory/movements", Permission.Audit, Query: store),
            new("GET /api/v1/stores/{storeId}/inventory-movements/{movementId}", Permission.Audit),
            new("GET /api/v1/orders", Permission.Read, Query: store),
            new("GET /api/v1/orders/{id}", Permission.OrderById),
            new("GET /api/v1/orders/{id}/events", Permission.OrderById),
            new("GET /api/v1/stores/{storeId}/orders/{orderId}", Permission.Read),
            .. ReportRequests([storeId]),
            new("POST /api/v1/admin/users", Permission.Administration,
                new { identityIssuer = Issuer, identitySubject = "matrix-new" }),
            // The fixture already has the membership, so PUT updates it.
            new("PUT /api/v1/admin/users/{userId}/store-memberships/{storeId}", Permission.Administration, new { role = "viewer" }, Success: 200),
            new("DELETE /api/v1/admin/users/{userId}/store-memberships/{storeId}", Permission.Administration),
            new("POST /api/v1/stores", Permission.Administration,
                new { code = "THIRD", name = "Third", city = "Tampa", countryCode = "US" }),
            new("PATCH /api/v1/stores/{storeId}", Permission.Administration, new { name = "Renamed" }),
            new("POST /api/v1/products", Permission.Administration, new { sku = "NEW", name = "New", unitPrice = 1.25m }),
            new("PATCH /api/v1/products/{productId}", Permission.Administration, new { name = "Renamed" }),
            new("PATCH /api/v1/inventory/{storeId}/{productId}/reorder-threshold", Permission.InventoryWrite,
                new { reorderThreshold = 3 }),
            new("POST /api/v1/inventory/adjustments", Permission.InventoryWrite,
                new { storeId, productId = OrderFirstProduct, kind = "receipt", quantityDelta = 1, reason = "Delivery" }),
            new("POST /api/v1/orders", Permission.OrderWrite,
                new { storeId, items = new[] { new { productId = OrderFirstProduct, quantity = 1 } } }),
            new("POST /api/v1/orders/{id}/confirm", Permission.CloseOrder),
            new("POST /api/v1/orders/{id}/cancel", Permission.CloseOrder)
        ];
    }

    private static PermissionRequest[] ReportRequests(Guid[] storeIds)
    {
        var stores = $"?storeIds={string.Join(",", storeIds)}";
        var instants = stores + "&from=2026-01-01T00:00:00Z&to=2026-01-02T00:00:00Z";
        var dates = stores + "&from=2026-01-01&to=2026-01-02";
        return
        [
            new("POST /api/v1/analytics/orders/summary", Permission.Read, new { storeIds, from = CreatedAt, to = CreatedAt.AddDays(1) }),
            new("GET /api/v1/analytics/operations", Permission.Read, Query: stores),
            new("GET /api/v1/analytics/sales", Permission.Read, Query: instants),
            new("GET /api/v1/analytics/top-products", Permission.Read, Query: instants),
            new("GET /api/v1/analytics/daily-orders", Permission.Read, Query: dates),
            new("GET /api/v1/analytics/daily-sales", Permission.Read, Query: dates)
        ];
    }

    private static async Task AssertDeniedAsync(HttpResponseMessage response, HttpStatusCode status, CancellationToken ct)
    {
        await HttpContract.ProblemAsync(response, status, ct);
        Assert.Null(response.Headers.Location);
        Assert.False(response.Headers.Contains("Idempotency-Replayed"));
        using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        Assert.Equal(new[] { "code", "correlationId", "detail", "instance", "status", "title", "type" },
            body.RootElement.EnumerateObject().Select(p => p.Name).Order());
    }

    private static async Task CheckMixedStoresAsync(PolicyApi api, string token, Guid own, Guid foreign, Guid foreignOrder,
        CancellationToken ct)
    {
        foreach (var request in ReportRequests([own, foreign]))
        {
            var op = ApiOperation.All.Single(row => row.Key == request.Key);
            using var denied = await api.SendAsync(new HttpMethod(op.Method), op.Path + request.Query, token, ct, request.Body);
            await AssertDeniedAsync(denied, HttpStatusCode.Forbidden, ct);
        }
        using var hidden = await api.SendAsync(HttpMethod.Get, $"{StoreCollection}/{own}/orders/{foreignOrder}", token, ct);
        await AssertDeniedAsync(hidden, HttpStatusCode.NotFound, ct);
    }

    private static async Task CheckDirectoryScopeAsync(PolicyApi api, string token, Guid[] stores, CancellationToken ct)
    {
        foreach (var (route, field) in new[] { (StoreCollection, "id"), (OrdersRoute, "storeId") })
        {
            using var response = await api.SendAsync(HttpMethod.Get, route, token, ct);
            var page = await HttpContract.SuccessAsync(response, HttpStatusCode.OK, ct);
            Assert.Equal(JsonValueKind.Null, page.GetProperty("nextCursor").ValueKind);
            var ids = page.GetProperty("items").EnumerateArray().Select(row => row.GetProperty(field).GetGuid());
            Assert.Equal(stores.Order(), ids.Distinct().Order());
        }
    }

    private static async Task<(string StockAndOrders, string Administration)> PermissionStateAsync(
        RetailFlowDbContext db, CancellationToken ct) =>
        (await CaptureOrderWriteStateAsync(db, ct), await db.Database.SqlQueryRaw<string>("""
            SELECT jsonb_build_array(
                (SELECT jsonb_agg(t ORDER BY to_jsonb(t)) FROM retailflow.stores t),
                (SELECT jsonb_agg(t ORDER BY to_jsonb(t)) FROM retailflow.products t),
                (SELECT jsonb_agg(t ORDER BY to_jsonb(t)) FROM retailflow.users t),
                (SELECT jsonb_agg(t ORDER BY to_jsonb(t)) FROM retailflow.pending_user_access t),
                (SELECT jsonb_agg(t ORDER BY to_jsonb(t)) FROM retailflow.store_memberships t),
                (SELECT jsonb_agg(t ORDER BY to_jsonb(t)) FROM retailflow.access_audit t)
            )::text AS "Value"
            """).SingleAsync(ct));
}
