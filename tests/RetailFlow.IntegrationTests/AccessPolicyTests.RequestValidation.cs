using System.Net;
using System.Text;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Fact]
    public Task RequestValidationRejectsLossyProductPricesBeforeAnyWrite() => RunAsync(async (db, api, ct) =>
    {
        var (_, token) = await SeedContractAsync(db, api, ct);
        var http = new ContractClient(api, token, ct);
        var baseline = await PermissionStateAsync(db, ct);
        foreach (var price in new[] { "1e-100", "-1e-100", "0.010000000000000000000000000001", "9999999999.990000000000000001", "1e100" })
        {
            using var create = new StringContent($$"""{"sku":"EXACT","name":"Exact","unitPrice":{{price}}}""", Encoding.UTF8, "application/json");
            using var patch = new StringContent($$"""{"unitPrice":{{price}}}""", Encoding.UTF8, "application/json");
            await http.ErrorAsync(HttpMethod.Post, ProductCollection, HttpStatusCode.BadRequest, "validation-failed", create);
            await http.ErrorAsync(HttpMethod.Patch, $"{ProductCollection}/{OrderFirstProduct}", HttpStatusCode.BadRequest, "validation-failed", patch);
        }
        Assert.Equal(baseline, await PermissionStateAsync(db, ct));

        using var valid = new StringContent("""{"sku":"EXACT","name":"Exact","unitPrice":12300e-4}""", Encoding.UTF8, "application/json");
        using var response = await api.SendAsync(HttpMethod.Post, ProductCollection, token, ct, valid);
        var saved = await HttpContract.SuccessAsync(response, HttpStatusCode.Created, ct);
        Assert.Equal(1.23m, saved.GetProperty("unitPrice").GetDecimal());
    });

    [Fact]
    public Task RequestValidationRejectsMalformedUtcWindowsAcrossEndpoints() => RunAsync(async (db, api, ct) =>
    {
        var (storeId, token) = await SeedContractAsync(db, api, ct);
        var http = new ContractClient(api, token, ct);
        const string end = "2026-01-02T00:00:00Z";
        foreach (var start in new[] { "2026-01-01T00:00:00.Z", "2026-01-01T00:00:00.1234567Z",
                     "2026-01-01T00:00:00+00:30", "2026-01-01T00:00:00+0:00", end, "2026-01-03T00:00:00Z" })
        {
            var from = Uri.EscapeDataString(start);
            foreach (var path in new[]
            {
                $"{OrdersRoute}?createdFrom={from}&createdBefore={end}",
                $"{MovementHistoryRoute}?storeId={storeId}&occurredFrom={from}&occurredBefore={end}",
                $"/api/v1/analytics/sales?storeIds={storeId}&from={from}&to={end}",
                $"/api/v1/analytics/top-products?storeIds={storeId}&from={from}&to={end}"
            })
            {
                await http.ErrorAsync(HttpMethod.Get, path, HttpStatusCode.BadRequest, "validation-failed");
            }
            await http.ErrorAsync(HttpMethod.Post, SummaryRoute, HttpStatusCode.BadRequest, "validation-failed",
                new { storeIds = new[] { storeId }, from = start, to = end });
        }
        foreach (var start in new[] { "2026-01-01T00:00:00Z", "2026-01-01T00:00:00.1Z", "2026-01-01T00:00:00.123456+00:00" })
        {
            using var response = await api.SendAsync(HttpMethod.Post, SummaryRoute, token, ct,
                new { storeIds = new[] { storeId }, from = start, to = end });
            await HttpContract.SuccessAsync(response, HttpStatusCode.OK, ct);
        }
    });

    [Fact]
    public Task RequestValidationRejectsUnexpectedQueriesOnDetailsAndWrites() => RunAsync(async (db, api, ct) =>
    {
        var (storeId, token) = await SeedContractAsync(db, api, ct);
        var http = new ContractClient(api, token, ct);
        var baseline = await PermissionStateAsync(db, ct);
        await http.ErrorAsync(HttpMethod.Get, $"{ProductCollection}/{OrderFirstProduct}?limit=999", HttpStatusCode.BadRequest, "validation-failed");
        foreach (var query in new[] { "storeId=bad", $"storeId={Guid.Empty}", $"storeId={storeId}&extra=true", "extra=true" })
        {
            await http.ErrorAsync(HttpMethod.Get, $"{InventoryDetailPath(storeId, OrderFirstProduct)}?{query}", HttpStatusCode.BadRequest, "validation-failed");
            await http.ErrorAsync(HttpMethod.Post, $"{ConfirmRoute(SeedId.Order("missing"))}?{query}", HttpStatusCode.BadRequest, "validation-failed");
        }
        await http.ErrorAsync(HttpMethod.Post, $"{ProductCollection}?unsupported=true", HttpStatusCode.BadRequest, "validation-failed",
            new { sku = "THIRD", name = "Third", unitPrice = 10m });
        Assert.Equal(baseline, await PermissionStateAsync(db, ct));
    });

    [Fact]
    public Task RequestValidationEnforcesDailyDatesAndExactQueryIds() => RunAsync(async (db, api, ct) =>
    {
        var (storeId, token) = await SeedContractAsync(db, api, ct);
        var http = new ContractClient(api, token, ct);
        foreach (var route in new[] { "daily-orders", "daily-sales" })
        {
            foreach (var query in new[] { "from=2026-02-29&to=2026-03-01", "from=2026-01-01%00&to=2026-01-02",
                         "from=2026-01-01&to=2027-01-03", "from=2026-01-01&to=2026-01-02&includeEmpty=true%00" })
            {
                await http.ErrorAsync(HttpMethod.Get, $"/api/v1/analytics/{route}?storeIds={storeId}&{query}",
                    HttpStatusCode.BadRequest, "validation-failed");
            }
        }
        foreach (var path in new[] { $"{OrdersRoute}?storeId={storeId:N}", $"{MovementHistoryRoute}?storeId={storeId}&orderId={Guid.Empty}",
                     $"{ReplenishmentRoute}?storeId={storeId}&productId={OrderFirstProduct:N}" })
        {
            await http.ErrorAsync(HttpMethod.Get, path, HttpStatusCode.BadRequest, "validation-failed");
        }
        await http.ErrorAsync(HttpMethod.Get, $"{ProductCollection}?cursor={new string('a', 4097)}", HttpStatusCode.BadRequest, "invalid-cursor");
    });

    [Fact]
    public Task RequestValidationRejectsInvalidNestedValuesAndLengthBoundaries() => RunAsync(async (db, api, ct) =>
    {
        var (storeId, token) = await SeedContractAsync(db, api, ct);
        var http = new ContractClient(api, token, ct);
        var baseline = await PermissionStateAsync(db, ct);
        foreach (var patch in new object[]
        {
            new { name = new string('a', 201) }, new { city = new string('c', 101) },
            new { region = new string('r', 101) }, new { countryCode = "USA" }, new { name = (string?)null, isActive = false }
        })
        {
            await http.ErrorAsync(HttpMethod.Patch, $"{StoreCollection}/{storeId}", HttpStatusCode.BadRequest, "validation-failed", patch);
        }
        await http.ErrorAsync(HttpMethod.Patch, $"{ProductCollection}/{OrderFirstProduct}", HttpStatusCode.BadRequest, "validation-failed",
            new { description = new string('d', 1001) });
        await http.ErrorAsync(HttpMethod.Post, UserCollection, HttpStatusCode.BadRequest, "validation-failed",
            new { identityIssuer = Issuer, identitySubject = new string('u', 256) });
        foreach (var membership in new object?[] { null, new { storeId }, new { role = "viewer" }, new { storeId = Guid.Empty, role = "viewer" } })
        {
            await http.ErrorAsync(HttpMethod.Post, UserCollection, HttpStatusCode.BadRequest, "validation-failed",
                new { identityIssuer = Issuer, identitySubject = "new-user", memberships = new[] { membership } });
        }
        foreach (var item in new object?[] { null, new { productId = OrderFirstProduct }, new { quantity = 1 },
                     new { productId = Guid.Empty, quantity = 1 }, new { productId = OrderFirstProduct, quantity = 2147483648L } })
        {
            await http.ErrorAsync(HttpMethod.Post, OrdersRoute, HttpStatusCode.BadRequest, "validation-failed",
                new { storeId, items = new[] { item } }, "bad-line");
        }
        await http.ErrorAsync(HttpMethod.Patch, $"/api/v1/inventory/{storeId}/{OrderFirstProduct}/reorder-threshold",
            HttpStatusCode.BadRequest, "validation-failed", new { reorderThreshold = 2147483648L });
        await http.ErrorAsync(HttpMethod.Post, "/api/v1/inventory/adjustments", HttpStatusCode.BadRequest, "validation-failed",
            new { storeId, productId = OrderFirstProduct, kind = "receipt", quantityDelta = 1, reason = new string('x', 501) });
        await http.ErrorAsync(HttpMethod.Post, "/api/v1/inventory/adjustments", HttpStatusCode.BadRequest, "validation-failed",
            new { storeId, productId = OrderFirstProduct, kind = "correction", quantityDelta = -1, reasonCode = new string('A', 65) });
        Assert.Equal(baseline, await PermissionStateAsync(db, ct));
    });

    [Fact]
    public Task RequestValidationRejectsInvalidFiltersAndOversizedScopes() => RunAsync(async (db, api, ct) =>
    {
        var (storeId, token) = await SeedContractAsync(db, api, ct);
        var http = new ContractClient(api, token, ct);
        var baseline = await PermissionStateAsync(db, ct);
        var ids = Enumerable.Range(1, 101).Select(i => SeedId.Order($"scope-{i}")).ToArray();
        foreach (var query in new[] { "limit=2147483648", "limit=1%00", "limit=00001", "isActive=true%00", "search=" + new string('s', 201) })
        {
            await http.ErrorAsync(HttpMethod.Get, $"{ProductCollection}?{query}", HttpStatusCode.BadRequest, "validation-failed");
        }
        foreach (var scope in new[] { $"{storeId:N}", $"%20{storeId}", $"{storeId},", $"{storeId},{storeId}", string.Join(',', ids) })
        {
            await http.ErrorAsync(HttpMethod.Get, $"/api/v1/analytics/operations?storeIds={scope}", HttpStatusCode.BadRequest, "validation-failed");
        }
        await http.ErrorAsync(HttpMethod.Post, SummaryRoute, HttpStatusCode.BadRequest, "validation-failed",
            new { storeIds = ids, from = "2026-01-01T00:00:00Z", to = "2026-01-02T00:00:00Z" });
        await http.ErrorAsync(HttpMethod.Post, UserCollection, HttpStatusCode.BadRequest, "validation-failed",
            new { identityIssuer = Issuer, identitySubject = "new-user", memberships = ids.Select(id => new { storeId = id, role = "viewer" }) });
        await http.ErrorAsync(HttpMethod.Post, OrdersRoute, HttpStatusCode.BadRequest, "validation-failed",
            new { storeId, items = ids.Take(51).Select(id => new { productId = id, quantity = 1 }) }, "oversized-cart");
        Assert.Equal(baseline, await PermissionStateAsync(db, ct));
    });
}
