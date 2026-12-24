using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Application.Access;
using RetailFlow.Infrastructure.Persistence;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    private static async Task<(Guid StoreId, string Token)> SeedContractAsync(RetailFlowDbContext db, PolicyApi api, CancellationToken ct)
    {
        var (storeId, _) = await SeedOrderCreationAsync(db, ct);
        var admin = User("contract-admin", isAdmin: true);
        var store = await db.Stores.SingleAsync(ct);
        db.AddRange(admin, Membership(admin, store, StoreRoles.Manager), MakeStore("SECOND"));
        foreach (var balance in await db.Inventory.ToListAsync(ct))
        {
            balance.SetReorderThreshold(20, CreatedAt);
        }
        await db.SaveChangesAsync(ct);
        return (storeId, api.Token(admin.IdentitySubject, mfa: true));
    }

    [Fact]
    public Task AdministrationContractsPreserveResourceLocationsAndGrantShapes() => RunAsync(async (db, api, ct) =>
    {
        var (storeId, token) = await SeedContractAsync(db, api, ct);
        var http = new ContractClient(api, token, ct);
        await http.GetAsync(ProfileRoute, WireDto.Profile);

        var store = await http.CreateAsync(StoreCollection,
            new { code = "CONTRACT", name = "Contract store", city = "Tampa", countryCode = "US" }, WireDto.Store);
        await http.SendOkAsync(HttpMethod.Patch, $"{StoreCollection}/{store}", new { region = "FL" }, WireDto.Store);

        var product = await http.CreateAsync(ProductCollection,
            new { sku = "CONTRACT", name = "Sample", unitPrice = 1.25m }, WireDto.Product);
        await http.SendOkAsync(HttpMethod.Patch, $"{ProductCollection}/{product}", new { description = "Updated" }, WireDto.Product);
        await http.GetAsync($"{StoreCollection}/{storeId}/products/{product}", WireDto.StoreProduct);

        var user = await http.CreateAsync(UserCollection, new { identityIssuer = Issuer, identitySubject = "contract-user" }, WireDto.User);
        var membership = $"{UserCollection}/{user}/store-memberships/{storeId}";
        using var added = await api.SendAsync(HttpMethod.Put, membership, token, ct, new { role = "viewer" });
        var grant = await HttpContract.SuccessAsync(added, HttpStatusCode.Created, ct);
        WireDto.Grant(grant);
        AssertLocation(added, membership);
        AssertPersisted(grant, await http.GetAsync(membership, WireDto.Grant));
        await http.SendOkAsync(HttpMethod.Put, membership, new { role = "associate" }, WireDto.Grant);
        var account = await http.GetAsync($"{UserCollection}/{user}", WireDto.User);
        Assert.Equal("associate", Assert.Single(account.GetProperty("memberships").EnumerateArray()).GetProperty("role").GetString());
        using var deleted = await api.SendAsync(HttpMethod.Delete, membership, token, ct);
        await HttpContract.SuccessAsync(deleted, HttpStatusCode.NoContent, ct);
        await http.ErrorAsync(HttpMethod.Get, membership, HttpStatusCode.NotFound, "not-found");
    });

    [Fact]
    public Task StockContractsExposeBalancesAndTheCommittedMovementAtItsLocation() => RunAsync(async (db, api, ct) =>
    {
        var (storeId, token) = await SeedContractAsync(db, api, ct);
        var http = new ContractClient(api, token, ct);
        var stock = InventoryDetailPath(storeId, OrderFirstProduct);
        using var changed = await api.SendAsync(HttpMethod.Patch, $"{stock}/reorder-threshold", token, ct,
            new { reorderThreshold = 15 });
        await HttpContract.SuccessAsync(changed, HttpStatusCode.NoContent, ct);

        using var received = await api.SendAsync(HttpMethod.Post, AdjustmentsRoute, token, ct,
            new { storeId, productId = OrderFirstProduct, kind = "receipt", quantityDelta = 3, reason = "Delivery" });
        var movement = await HttpContract.SuccessAsync(received, HttpStatusCode.Created, ct);
        WireDto.UserMovement(movement);
        var location = $"{StoreCollection}/{storeId}/inventory-movements/{movement.GetProperty("id").GetGuid()}";
        AssertLocation(received, location);
        Assert.True(JsonElement.DeepEquals(movement, await http.GetAsync(location, WireDto.UserMovement)));
        var detail = await http.GetAsync(stock, WireDto.Stock);
        Assert.Equal(15, detail.GetProperty("reorderThreshold").GetInt32());
        Assert.Equal((13, 0, 13), InventoryQuantities(detail));
        Assert.True(JsonElement.DeepEquals(detail,
            await http.GetAsync($"{StoreCollection}/{storeId}/inventory/{OrderFirstProduct}", WireDto.Stock)));
    });

    [Fact]
    public Task OrderAndAnalyticsContractsPreserveSnapshotsAndDistinguishReplays() => RunAsync(async (db, api, ct) =>
    {
        var (storeId, token) = await SeedContractAsync(db, api, ct);
        var http = new ContractClient(api, token, ct);
        using var created = await SubmitOrderAsync(api, storeId, token, ct, "first");
        var order = await HttpContract.SuccessAsync(created, HttpStatusCode.Created, ct);
        WireDto.Order(order);
        var id = order.GetProperty("id").GetGuid();
        var location = $"{StoreCollection}/{storeId}/orders/{id}";
        AssertLocation(created, location);
        Assert.Equal("false", Assert.Single(created.Headers.GetValues("Idempotency-Replayed")));
        using var replay = await SubmitOrderAsync(api, storeId, token, ct, "first", reverse: true);
        Assert.True(JsonElement.DeepEquals(order, await HttpContract.SuccessAsync(replay, HttpStatusCode.OK, ct)));
        AssertLocation(replay, location);
        Assert.Equal("true", Assert.Single(replay.Headers.GetValues("Idempotency-Replayed")));
        Assert.True(JsonElement.DeepEquals(order, await http.GetAsync(location, WireDto.Order)));
        Assert.True(JsonElement.DeepEquals(order, await http.GetAsync($"{OrdersRoute}/{id}", WireDto.Order)));

        var confirmed = await http.SendOkAsync(HttpMethod.Post, ConfirmRoute(id), null, WireDto.Order);
        Assert.Equal("confirmed", confirmed.GetProperty("status").GetString());
        await http.GetAsync($"{OrdersRoute}/{id}/events", WireDto.Events);
        using var another = await SubmitOrderAsync(api, storeId, token, ct, "second");
        Assert.Equal(HttpStatusCode.Created, another.StatusCode);
        var cancelled = await http.SendOkAsync(HttpMethod.Post, CancelRoute(await ReadOrderIdAsync(another, ct)), null, WireDto.Order);
        Assert.Equal("cancelled", cancelled.GetProperty("status").GetString());

        var start = order.GetProperty("createdAt").GetDateTime().Date;
        var end = cancelled.GetProperty("closedAt").GetDateTime().Date.AddDays(1);
        var window = FormattableString.Invariant($"storeIds={storeId}&from={start:yyyy-MM-dd}&to={end:yyyy-MM-dd}");
        var instants = FormattableString.Invariant($"storeIds={storeId}&from={start:yyyy-MM-dd}T00:00:00Z&to={end:yyyy-MM-dd}T00:00:00Z");
        var sales = await http.GetAsync($"{SalesRoute}?{instants}", WireDto.Sales);
        Assert.Equal(18.75m, sales.GetProperty("completedSalesUsd").GetDecimal());
        Assert.Equal(1, sales.GetProperty("completedOrders").GetInt32());
        await http.GetAsync($"/api/v1/analytics/top-products?{instants}", WireDto.Rows(WireDto.TopProduct));
        await http.GetAsync($"/api/v1/analytics/daily-orders?{window}", WireDto.Rows(WireDto.DailyOrders));
        await http.GetAsync($"/api/v1/analytics/daily-sales?{window}", WireDto.Rows(WireDto.DailySales));
        await http.GetAsync($"/api/v1/analytics/operations?storeIds={storeId}", WireDto.Operations);
        await http.SendOkAsync(HttpMethod.Post, SummaryRoute, new { storeIds = new[] { storeId }, from = start, to = end },
            WireDto.Rows(WireDto.StoreSummary));
    });

    [Fact]
    public Task EveryCursorCollectionMatchesItsUnpagedSnapshotAndRejectsInvalidOptions() => RunAsync(async (db, api, ct) =>
    {
        var (storeId, token) = await SeedContractAsync(db, api, ct);
        var http = new ContractClient(api, token, ct);
        foreach (var key in new[] { "page-one", "page-two" })
        {
            using var response = await SubmitOrderAsync(api, storeId, token, ct, key);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }

        var store = $"{StoreCollection}/{storeId}";
        await http.CheckPagesAsync(StoreCollection, WireDto.Store);
        await http.CheckPagesAsync(UserCollection, WireDto.UserSummary);
        await http.CheckPagesAsync(ProductCollection, WireDto.ProductSummary);
        await http.CheckPagesAsync($"{store}/products", WireDto.ProductSummary);
        await http.CheckPagesAsync($"{store}/inventory", WireDto.StockRow);
        await http.CheckPagesAsync($"/api/v1/inventory/low-stock?storeId={storeId}", WireDto.StockRow);
        await http.CheckPagesAsync($"{ReplenishmentRoute}?storeId={storeId}", WireDto.Replenishment);
        await http.CheckPagesAsync($"{MovementHistoryRoute}?storeId={storeId}", WireDto.UserMovement);
        await http.CheckPagesAsync($"{OrdersRoute}?storeId={storeId}", WireDto.OrderSummary);
    });

    private static void AssertPersisted(JsonElement created, JsonElement retrieved)
    {
        // PostgreSQL stores whole microseconds. Only the last .NET tick digit may be lost.
        foreach (var field in created.EnumerateObject())
        {
            var saved = retrieved.GetProperty(field.Name);
            if (field.Name is "createdAt" or "updatedAt" or "grantedAt")
            {
                var ticks = field.Value.GetDateTime().Ticks;
                Assert.Equal(ticks - ticks % TimeSpan.TicksPerMicrosecond, saved.GetDateTime().Ticks);
            }
            else
            {
                Assert.True(JsonElement.DeepEquals(field.Value, saved), field.Name);
            }
        }
    }

    private static void AssertLocation(HttpResponseMessage response, string expected)
    {
        var request = response.RequestMessage!.RequestUri!;
        var location = Assert.IsType<Uri>(response.Headers.Location);
        Assert.Equal(new Uri(request, expected), new Uri(request, location));
    }

    private sealed class ContractClient(PolicyApi api, string token, CancellationToken ct)
    {
        public Task<JsonElement> GetAsync(string path, Action<JsonElement> check) =>
            SendOkAsync(HttpMethod.Get, path, null, check);

        public async Task<JsonElement> SendOkAsync(HttpMethod method, string path, object? input, Action<JsonElement> check)
        {
            using var response = await api.SendAsync(method, path, token, ct, input);
            var body = await HttpContract.SuccessAsync(response, HttpStatusCode.OK, ct);
            check(body);
            return body;
        }

        public async Task<Guid> CreateAsync(string path, object input, Action<JsonElement> check)
        {
            using var response = await api.SendAsync(HttpMethod.Post, path, token, ct, input);
            var body = await HttpContract.SuccessAsync(response, HttpStatusCode.Created, ct);
            check(body);
            var id = body.GetProperty("id").GetGuid();
            var location = $"{path}/{id}";
            AssertLocation(response, location);
            AssertPersisted(body, await GetAsync(location, check));
            return id;
        }

        public async Task ErrorAsync(HttpMethod method, string path, HttpStatusCode status, string code,
            object? body = null, string? key = null)
        {
            using var response = await api.SendAsync(method, path, token, ct, body, key);
            await HttpContract.ProblemAsync(response, status, ct, code);
        }

        public async Task CheckPagesAsync(string path, Action<JsonElement> checkRow)
        {
            var prefix = path + (path.Contains('?') ? "&" : "?");
            var check = WireDto.Page(checkRow);
            var baseline = await GetAsync(prefix + "limit=100", check);
            Assert.Equal(JsonValueKind.Null, baseline.GetProperty("nextCursor").ValueKind);
            var expected = baseline.GetProperty("items").EnumerateArray().ToArray();
            Assert.True(expected.Length >= 2, path);
            var url = prefix + "limit=1";
            for (var i = 0; i < expected.Length; i++)
            {
                var page = await GetAsync(url, check);
                var item = Assert.Single(page.GetProperty("items").EnumerateArray());
                Assert.True(JsonElement.DeepEquals(expected[i], item), $"{path} row {i}");
                var cursor = page.GetProperty("nextCursor").GetString();
                if (i == expected.Length - 1)
                {
                    Assert.Null(cursor);
                }
                else
                {
                    url = Next(prefix + "limit=1", cursor);
                }
            }

            foreach (var query in new[] { "limit=0", "limit=101", "limit=2147483648", "limit=1%00", "limit=1&limit=2", "unsupported=true" })
            {
                await ErrorAsync(HttpMethod.Get, prefix + query, HttpStatusCode.BadRequest, "validation-failed");
            }
            await ErrorAsync(HttpMethod.Get, prefix + "cursor=invalid", HttpStatusCode.BadRequest, "invalid-cursor");
        }
    }
}
