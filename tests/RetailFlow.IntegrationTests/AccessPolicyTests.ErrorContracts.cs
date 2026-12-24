using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Fact]
    public Task HttpContractMatrixRejectsInvalidTokensDisabledAccountsAndUnexpectedBodies() => RunAsync(async (db, api, ct) =>
    {
        var (storeId, token) = await SeedContractAsync(db, api, ct);
        db.UserAccounts.Add(User("disabled-contract", isAdmin: true, disabled: true));
        await db.SaveChangesAsync(ct);
        var disabled = api.Token("disabled-contract", mfa: true);
        foreach (var operation in ApiOperation.All.Where(op => op.Policy is not null))
        {
            var path = ContractPath(operation, storeId);
            var method = new HttpMethod(operation.Method);
            using var invalid = await api.SendAsync(method, path, "invalid-token", ct);
            await HttpContract.ProblemAsync(invalid, HttpStatusCode.Unauthorized, ct);
            using var denied = await api.SendAsync(method, path, disabled, ct);
            await HttpContract.ProblemAsync(denied, HttpStatusCode.Forbidden, ct);
            if (!operation.JsonBody)
            {
                using var unexpected = await api.SendAsync(method, path, token, ct, new { unexpected = true });
                await HttpContract.ProblemAsync(unexpected, HttpStatusCode.BadRequest, ct);
            }
        }
    });

    [Fact]
    public Task HttpContractMatrixRejectsMalformedDuplicateAndUnsupportedJsonOnEveryBodyRoute() => RunAsync(async (db, api, ct) =>
    {
        var (storeId, token) = await SeedContractAsync(db, api, ct);
        var http = new ContractClient(api, token, ct);
        var baseline = await PermissionStateAsync(db, ct);
        var inputs = new Dictionary<string, object>
        {
            ["POST /api/v1/admin/users"] = new { identityIssuer = Issuer, identitySubject = "new-user" },
            ["PUT /api/v1/admin/users/{userId}/store-memberships/{storeId}"] = new { role = "viewer" },
            ["POST /api/v1/stores"] = new { code = "THIRD", name = "Third", city = "Tampa", countryCode = "US" },
            ["PATCH /api/v1/stores/{storeId}"] = new { name = "Updated" },
            ["POST /api/v1/products"] = new { sku = "THIRD", name = "Third", unitPrice = 2.50m },
            ["PATCH /api/v1/products/{productId}"] = new { name = "Updated" },
            ["PATCH /api/v1/inventory/{storeId}/{productId}/reorder-threshold"] = new { reorderThreshold = 2 },
            ["POST /api/v1/inventory/adjustments"] = new { storeId, productId = OrderFirstProduct, kind = "receipt", quantityDelta = 1, reason = "Delivery" },
            ["POST /api/v1/orders"] = new { storeId, items = new[] { new { productId = OrderFirstProduct, quantity = 1 } } },
            ["POST /api/v1/analytics/orders/summary"] = new { storeIds = new[] { storeId }, from = "2026-01-01T00:00:00Z", to = "2026-01-02T00:00:00Z" }
        };

        var routes = ApiOperation.All.Where(op => op.JsonBody).ToArray();
        Assert.Equal(routes.Select(op => op.Key).Order(), inputs.Keys.Order());
        foreach (var operation in routes)
        {
            var path = ContractPath(operation, storeId);
            var method = new HttpMethod(operation.Method);
            var key = path == OrdersRoute ? "contract-json" : null;
            var json = JsonSerializer.Serialize(inputs[operation.Key]);
            // Each fixture contains only required fields, or a single editable PATCH field.
            var fields = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;
            await http.ErrorAsync(method, path, HttpStatusCode.BadRequest, "validation-failed", null, key);
            foreach (var field in fields.Keys)
            {
                var partial = new Dictionary<string, JsonElement>(fields);
                partial.Remove(field);
                await http.ErrorAsync(method, path, HttpStatusCode.BadRequest, "validation-failed", partial, key);
                partial[field] = JsonSerializer.SerializeToElement<object?>(null);
                await http.ErrorAsync(method, path, HttpStatusCode.BadRequest, "validation-failed", partial, key);
            }
            await http.ErrorAsync(method, path + "?unexpected=true", HttpStatusCode.BadRequest, "validation-failed", fields, key);
            var first = JsonSerializer.Deserialize<JsonElement>(json).EnumerateObject().First();
            var duplicate = json[..^1] + $",\"{first.Name}\":{first.Value.GetRawText()}}}";
            foreach (var invalid in new[] { json[..^1], duplicate, json[..^1] + ",\"unexpected\":true}" })
            {
                await http.ErrorAsync(method, path, HttpStatusCode.BadRequest, "validation-failed",
                    new StringContent(invalid, Encoding.UTF8, "application/json"), key);
            }
            await http.ErrorAsync(method, path, HttpStatusCode.UnsupportedMediaType, "unsupported-media-type",
                new StringContent(json, Encoding.UTF8, "text/plain"), key);
        }
        Assert.Equal(baseline, await PermissionStateAsync(db, ct));
    });

    [Fact]
    public Task HttpContractMatrixIdentifiesDuplicateValuesAndInvalidQuantitiesWithoutWrites() => RunAsync(async (db, api, ct) =>
    {
        var (storeId, token) = await SeedContractAsync(db, api, ct);
        var http = new ContractClient(api, token, ct);
        var baseline = await CaptureOrderWriteStateAsync(db, ct);
        await http.ErrorAsync(HttpMethod.Post, StoreCollection, HttpStatusCode.Conflict, "store-code-conflict",
            new { code = " orders ", name = "Duplicate", city = "Tampa", countryCode = "US" });
        await http.ErrorAsync(HttpMethod.Post, ProductCollection, HttpStatusCode.Conflict, "product-sku-conflict",
            new { sku = " first ", name = "Duplicate", unitPrice = 1m });
        await http.ErrorAsync(HttpMethod.Post, UserCollection, HttpStatusCode.Conflict, "identity-already-provisioned",
            new { identityIssuer = Issuer, identitySubject = "order-associate" });

        foreach (var quantity in new[] { 0m, -1m, 1.5m, 2147483648m })
        {
            await http.ErrorAsync(HttpMethod.Post, OrdersRoute, HttpStatusCode.BadRequest, "validation-failed",
                new { storeId, items = new[] { new { productId = OrderFirstProduct, quantity } } }, "contract-quantity");
            await http.ErrorAsync(HttpMethod.Post, AdjustmentsRoute, HttpStatusCode.BadRequest, "validation-failed",
                new { storeId, productId = OrderFirstProduct, kind = "receipt", quantityDelta = quantity, reason = "Delivery" });
        }
        await http.ErrorAsync(HttpMethod.Patch, $"{InventoryDetailPath(storeId, OrderFirstProduct)}/reorder-threshold",
            HttpStatusCode.BadRequest, "validation-failed", new { reorderThreshold = -1 });
        Assert.Equal(2, await db.Stores.CountAsync(ct));
        Assert.Equal(2, await db.Products.CountAsync(ct));
        Assert.Equal(2, await db.UserAccounts.CountAsync(ct));
        Assert.Equal(baseline, await CaptureOrderWriteStateAsync(db, ct));
    });

    [Fact]
    public Task HttpContractMatrixDistinguishesMissingResourcesUnsupportedMethodsAndQueryOptions() => RunAsync(async (db, api, ct) =>
    {
        var (storeId, token) = await SeedContractAsync(db, api, ct);
        var http = new ContractClient(api, token, ct);
        var missing = SeedId.Order("missing");
        var store = $"{StoreCollection}/{storeId}";
        foreach (var path in new[]
        {
            $"{store}/inventory-movements/{missing}", InventoryDetailPath(storeId, missing),
            $"{OrdersRoute}/{missing}", $"{OrdersRoute}/{missing}/events", $"{store}/orders/{missing}"
        })
        {
            await http.ErrorAsync(HttpMethod.Get, path, HttpStatusCode.NotFound, "not-found");
        }
        await http.ErrorAsync(HttpMethod.Post, ConfirmRoute(missing), HttpStatusCode.NotFound, "not-found");
        await http.ErrorAsync(HttpMethod.Post, CancelRoute(missing), HttpStatusCode.NotFound, "not-found");
        await http.ErrorAsync(HttpMethod.Patch, $"{ProductCollection}/{missing}", HttpStatusCode.NotFound, "not-found", new { name = "Missing" });
        await http.ErrorAsync(HttpMethod.Patch, $"{StoreCollection}/{missing}", HttpStatusCode.NotFound, "not-found", new { name = "Missing" });

        using var method = await api.SendAsync(HttpMethod.Delete, ProductCollection, token, ct);
        await HttpContract.ProblemAsync(method, HttpStatusCode.MethodNotAllowed, ct, "method-not-allowed");
        Assert.Equal(new[] { "GET", "POST" }, method.Content.Headers.Allow.Order());

        const string days = "&from=2026-01-01&to=2026-01-02";
        const string instants = "&from=2026-01-01T00:00:00Z&to=2026-01-02T00:00:00Z";
        foreach (var (route, range) in new[] { ("operations", ""), ("sales", instants), ("top-products", instants),
                     ("daily-orders", days), ("daily-sales", days) })
        {
            var path = $"/api/v1/analytics/{route}?storeIds={storeId}{range}";
            using var valid = await api.SendAsync(HttpMethod.Get, path, token, ct);
            await HttpContract.SuccessAsync(valid, HttpStatusCode.OK, ct);
            await http.ErrorAsync(HttpMethod.Get, path + "&unsupported=true", HttpStatusCode.BadRequest, "validation-failed");
            await http.ErrorAsync(HttpMethod.Get, path + $"&storeIds={storeId}", HttpStatusCode.BadRequest, "validation-failed");
        }
    });

    private static string ContractPath(ApiOperation operation, Guid storeId, Guid? orderId = null, Guid? movementId = null) => operation.Path
        .Replace("{storeId}", storeId.ToString("D"), StringComparison.Ordinal)
        .Replace("{productId}", OrderFirstProduct.ToString("D"), StringComparison.Ordinal)
        .Replace("{userId}", SeedId.User(Issuer, "order-associate").ToString("D"), StringComparison.Ordinal)
        .Replace("{movementId}", (movementId ?? SeedId.Order("movement")).ToString("D"), StringComparison.Ordinal)
        .Replace("{orderId}", (orderId ?? SeedId.Order("order")).ToString("D"), StringComparison.Ordinal)
        .Replace("{id}", (orderId ?? SeedId.Order("order")).ToString("D"), StringComparison.Ordinal);
}
