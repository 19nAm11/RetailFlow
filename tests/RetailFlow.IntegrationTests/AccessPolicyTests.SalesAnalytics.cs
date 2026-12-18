using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Application.Access;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using RetailFlow.Infrastructure.Persistence;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    private const string SalesRoute = "/api/v1/analytics/sales";

    [Fact]
    public Task SalesReportsExactConfirmedTotalsInTheUtcClosureWindow() => RunAsync(async (db, api, ct) =>
    {
        var resources = await SeedStoreResourcesAsync(db, ct);
        var from = CreatedAt.AddMinutes(2);
        var to = CreatedAt.AddMinutes(4);
        var extra = new Product(Guid.NewGuid(), "SALES-EXTRA", "Extra", null, 7m, CreatedAt);
        db.AddRange(extra, new InventoryBalance(resources.North.Id, extra.Id, CreatedAt, onHand: 100),
            Membership(resources.Staff, resources.South, StoreRoles.Viewer));

        var first = NewOrder(resources.North.Id, [new(resources.Product.Id, 2, 12.34m), new(extra.Id, 3, 0.10m)]);
        var second = NewOrder(resources.North.Id, [new(resources.Product.Id, 1, 1.11m)]);
        var zero = NewOrder(resources.North.Id, [new(resources.Product.Id, 1, 0m)]);
        var before = NewOrder(resources.North.Id, [new(resources.Product.Id, 1, 8m)]);
        var atEnd = NewOrder(resources.North.Id, [new(resources.Product.Id, 1, 9m)]);
        var cancelled = NewOrder(resources.North.Id, [new(resources.Product.Id, 1, 5m)]);
        var expired = NewOrder(resources.North.Id, [new(resources.Product.Id, 1, 5m)], from);
        var south = NewOrder(resources.South.Id, [new(resources.Product.Id, 3, 2.01m)]);
        var large = NewOrder(resources.North.Id, [new(resources.Product.Id, 1_000_000, Product.MaxUnitPrice), new(extra.Id, 1, 0.01m)]);
        await db.SaveChangesAsync(ct);

        Assert.True(first.Confirm(resources.Staff.Id, from));
        Assert.True(second.Confirm(resources.Staff.Id, to.AddTicks(-10)));
        Assert.True(zero.Confirm(resources.Staff.Id, from));
        Assert.True(before.Confirm(resources.Staff.Id, from.AddTicks(-10)));
        Assert.True(atEnd.Confirm(resources.Staff.Id, to));
        Assert.True(cancelled.Cancel(resources.Staff.Id, from));
        Assert.True(expired.Expire(from));
        Assert.True(south.Confirm(resources.Staff.Id, from));
        Assert.True(large.Confirm(resources.Staff.Id, to.AddMinutes(2)));
        await db.SaveChangesAsync(ct);

        var token = api.Token(resources.Staff.IdentitySubject);
        await AssertTotalsAsync(3, 26.09m, from, to, resources.North.Id);
        await AssertTotalsAsync(4, 32.12m, from, to, resources.North.Id, resources.South.Id);
        await AssertTotalsAsync(1, 9m, to, to.AddMinutes(1), resources.North.Id);
        await AssertTotalsAsync(0, 0m, to.AddMinutes(1), to.AddMinutes(2), resources.North.Id, resources.South.Id);
        await AssertTotalsAsync(1, 9_999_999_999_990_000.01m, to.AddMinutes(2), to.AddMinutes(3), resources.North.Id);

        Assert.Empty(await db.OrderAnalytics.AsNoTracking().ToListAsync(ct));
        var authoritative = await db.Orders.AsNoTracking().ToArrayAsync(ct);
        await AssertSalesAndProductsMatchAsync(from.AddTicks(-10), from, resources.North.Id);
        await AssertSalesAndProductsMatchAsync(from, to, resources.North.Id, resources.South.Id);
        await AssertSalesAndProductsMatchAsync(to, to.AddMinutes(1), resources.North.Id);
        await AssertSalesAndProductsMatchAsync(to.AddMinutes(1), to.AddMinutes(2), resources.North.Id);
        await AssertSalesAndProductsMatchAsync(to.AddMinutes(2), to.AddMinutes(3), resources.North.Id);

        var creationDate = DateOnly.FromDateTime(CreatedAt);
        var counts = authoritative.Where(order => order.StoreId == resources.North.Id
            && order.CreatedAtUtc >= CreatedAt && order.CreatedAtUtc < CreatedAt.AddDays(1)).ToArray();
        var expectedDay = new DailyOrderCounts(creationDate,
            counts.LongCount(order => order.Status == OrderStatus.Reserved), counts.LongCount(order => order.Status == OrderStatus.Confirmed),
            counts.LongCount(order => order.Status == OrderStatus.Cancelled), counts.LongCount(order => order.Status == OrderStatus.Expired));
        using var daily = await api.SendAsync(HttpMethod.Get, DailyOrdersPath(creationDate, creationDate.AddDays(1), resources.North.Id), token, ct);
        Assert.Equal(HttpStatusCode.OK, daily.StatusCode);
        Assert.Equal(expectedDay, Assert.Single((await daily.Content.ReadFromJsonAsync<DailyOrderCounts[]>(ct))!));
        using var summary = await api.SendAsync(HttpMethod.Post, SummaryRoute, token, ct,
            new { storeIds = new[] { resources.North.Id }, from = CreatedAt, to = CreatedAt.AddDays(1) });
        Assert.Equal(HttpStatusCode.OK, summary.StatusCode);
        Assert.Equal(new StoreOrderSummary(resources.North.Id, expectedDay.Reserved, expectedDay.Confirmed, expectedDay.Cancelled, expectedDay.Expired),
            Assert.Single((await summary.Content.ReadFromJsonAsync<StoreOrderSummary[]>(ct))!));

        Order NewOrder(Guid store, OrderItem[] lines, DateTime? expiry = null)
        {
            var order = new Order(Guid.NewGuid(), store, resources.Staff.Id, CreatedAt, expiry ?? CreatedAt.AddMinutes(15), lines);
            db.Orders.Add(order);
            return order;
        }

        async Task AssertTotalsAsync(long count, decimal amount, DateTime start, DateTime end, params Guid[] stores)
        {
            using var response = await api.SendAsync(HttpMethod.Get, SalesPath(start, end, stores), token, ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            Assert.Equal(count, payload.RootElement.GetProperty("completedOrders").GetInt64());
            Assert.Equal(amount, payload.RootElement.GetProperty("completedSalesUsd").GetDecimal());
        }

        async Task AssertSalesAndProductsMatchAsync(DateTime start, DateTime end, params Guid[] stores)
        {
            var confirmed = authoritative.Where(order => stores.Contains(order.StoreId) && order.Status == OrderStatus.Confirmed &&
                order.ClosedAtUtc >= start && order.ClosedAtUtc < end).ToArray();
            var lines = confirmed.SelectMany(order => order.Items).ToArray();
            await AssertTotalsAsync(confirmed.LongLength, lines.Sum(item => item.LineTotal), start, end, stores);

            var catalog = await db.Products.AsNoTracking().ToDictionaryAsync(product => product.Id, ct);
            var expectedProducts = lines.GroupBy(item => item.ProductId)
                .Select(group => new ProductSalesTotals(group.Key, catalog[group.Key].Sku, catalog[group.Key].Name,
                    group.Sum(item => (long)item.Quantity), group.Sum(item => item.LineTotal)))
                .OrderByDescending(row => row.UnitsSold).ThenByDescending(row => row.CompletedSalesUsd).ThenBy(row => row.ProductId);
            using var response = await api.SendAsync(HttpMethod.Get, AnalyticsPath(TopProductsRoute, start, end, stores), token, ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(expectedProducts, (await response.Content.ReadFromJsonAsync<ProductSalesTotals[]>(ct))!);
        }
    });

    [Fact]
    public Task SalesRequiresAuthenticationAndReadAccessToEverySelectedStore() => RunAsync(async (db, api, ct) =>
    {
        var resources = await SeedStoreResourcesAsync(db, ct);
        var to = CreatedAt.AddMinutes(5);
        var token = api.Token(resources.Staff.IdentitySubject);
        var allowed = SalesPath(CreatedAt, to, resources.North.Id);
        using var anonymous = await api.SendAsync(HttpMethod.Get, allowed, null, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        foreach (var scope in new[] { resources.South.Id, Guid.NewGuid() })
        {
            using var response = await api.SendAsync(HttpMethod.Get, SalesPath(CreatedAt, to, resources.North.Id, scope), token, ct);
            await AssertForbiddenAsync(response, ct);
            Assert.DoesNotContain("completedSalesUsd", await response.Content.ReadAsStringAsync(ct));
        }
    });

    [Fact]
    public Task SalesRejectsInvalidScopesAndUtcWindows() => RunAsync(async (db, api, ct) =>
    {
        var resources = await SeedStoreResourcesAsync(db, ct);
        var token = api.Token(resources.Staff.IdentitySubject);
        var valid = SalesPath(CreatedAt, CreatedAt.AddMinutes(1), resources.North.Id);
        var storeOnly = $"{SalesRoute}?storeIds={resources.North.Id}";
        foreach (var (path, field) in new (string, string)[]
        {
            (SalesPath(CreatedAt, CreatedAt.AddMinutes(1)), "storeIds"),
            (SalesPath(CreatedAt, CreatedAt.AddMinutes(1), resources.North.Id, resources.North.Id), "storeIds"),
            (valid.Replace(resources.North.Id.ToString(), "invalid-store"), "storeIds"),
            (SalesPath(CreatedAt, CreatedAt, resources.North.Id), "to"),
            (storeOnly, "from"),
            ($"{storeOnly}&from=2026-01-01T01:00:00%2B01:00&to=2026-01-02T00:00:00Z", "from")
        })
        {
            using var response = await api.SendAsync(HttpMethod.Get, path, token, ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            Assert.True(problem.RootElement.GetProperty("errors").TryGetProperty(field, out _));
        }

        using var repeated = await api.SendAsync(HttpMethod.Get, $"{valid}&from=2026-01-01T00:00:00Z", token, ct);
        Assert.Equal(HttpStatusCode.BadRequest, repeated.StatusCode);
    });

    [Theory]
    [InlineData("2026-01-01T00:00:00.0000001Z", "2026-01-02T00:00:00Z")]
    [InlineData("2025-12-31T00:00:00Z", "2026-01-01T00:00:00.0000001Z")]
    public Task SummaryRejectsSubMicrosecondBoundaries(string from, string to) => RunAsync(async (db, api, ct) =>
    {
        var resources = await SeedStoreResourcesAsync(db, ct);
        var token = api.Token(resources.Staff.IdentitySubject);
        using var response = await api.SendAsync(HttpMethod.Post, SummaryRoute, token, ct,
            new { storeIds = new[] { resources.North.Id }, from, to });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    });

    private static string SalesPath(DateTime from, DateTime to, params Guid[] stores) => AnalyticsPath(SalesRoute, from, to, stores);

    private static string AnalyticsPath(string route, DateTime from, DateTime to, params Guid[] stores)
    {
        const string format = "yyyy-MM-dd'T'HH:mm:ss.FFFFFF'Z'";
        var query = new QueryBuilder
        {
            { "from", from.ToString(format, CultureInfo.InvariantCulture) },
            { "to", to.ToString(format, CultureInfo.InvariantCulture) }
        };
        if (stores.Length > 0)
        {
            query.Add("storeIds", string.Join(',', stores));
        }

        return route + query.ToQueryString();
    }
}
