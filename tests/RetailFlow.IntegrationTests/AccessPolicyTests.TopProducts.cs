using System.Net;
using System.Text.Json;
using RetailFlow.Application.Access;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    private const string TopProductsRoute = "/api/v1/analytics/top-products";

    [Fact]
    public Task TopProductsRanksOnlyConfirmedLinesWithStableTies() => RunAsync(async (db, api, ct) =>
    {
        var resources = await SeedStoreResourcesAsync(db, ct);
        var from = CreatedAt.AddMinutes(2);
        var to = CreatedAt.AddMinutes(4);
        var firstTie = AddProduct("RANK-A", Guid.Parse("10000000-0000-4000-8000-000000000001"));
        var secondTie = AddProduct("RANK-B", Guid.Parse("20000000-0000-4000-8000-000000000001"));
        var higherSales = AddProduct("RANK-C", Guid.NewGuid());
        var excluded = AddProduct("RANK-EXCLUDED", Guid.NewGuid());
        var main = resources.Product.Id;
        db.StoreMemberships.Add(Membership(resources.Staff, resources.South, StoreRoles.Viewer));

        var north = AddOrder(resources.North.Id,
            [new(main, 6, 1.25m), new(secondTie, 4, 2.50m), new(firstTie, 4, 2.50m), new(higherSales, 4, 3m)]);
        var south = AddOrder(resources.South.Id, [new(main, 4, 1m)]);
        var cancelled = AddOrder(resources.North.Id, [new(main, 50, 90m), new(excluded, 100, 99m)]);
        var expired = AddOrder(resources.North.Id, [new(main, 60, 90m), new(excluded, 100, 99m)], from);
        AddOrder(resources.North.Id, [new(main, 70, 90m), new(excluded, 100, 99m)]);
        var before = AddOrder(resources.North.Id, [new(excluded, 100, 99m)]);
        var atEnd = AddOrder(resources.North.Id, [new(excluded, 100, 99m)]);
        await db.SaveChangesAsync(ct);

        Assert.True(north.Confirm(resources.Staff.Id, from));
        Assert.True(south.Confirm(resources.Staff.Id, to.AddTicks(-10)));
        Assert.True(cancelled.Cancel(resources.Staff.Id, from));
        Assert.True(expired.Expire(from));
        Assert.True(before.Confirm(resources.Staff.Id, from.AddTicks(-10)));
        Assert.True(atEnd.Confirm(resources.Staff.Id, to));
        await db.SaveChangesAsync(ct);

        var token = api.Token(resources.Staff.IdentitySubject);
        var combined = AnalyticsPath(TopProductsRoute, from, to, resources.North.Id, resources.South.Id);
        Assert.Equal(new[] { (main, 10L, 11.50m), (higherSales, 4L, 12m), (firstTie, 4L, 10m), (secondTie, 4L, 10m) },
            await ReadRowsAsync(combined));
        Assert.Equal(new[] { (main, 10L, 11.50m), (higherSales, 4L, 12m), (firstTie, 4L, 10m) },
            await ReadRowsAsync($"{combined}&limit=3"));
        Assert.Equal((main, 6L, 7.50m), Assert.Single(await ReadRowsAsync($"{AnalyticsPath(TopProductsRoute, from, to, resources.North.Id)}&limit=1")));
        Assert.Empty(await ReadRowsAsync(AnalyticsPath(TopProductsRoute, to.AddMinutes(1), to.AddMinutes(2), resources.North.Id)));

        Guid AddProduct(string sku, Guid id)
        {
            db.AddRange(new Product(id, sku, sku, null, 75m, CreatedAt),
                new InventoryBalance(resources.North.Id, id, CreatedAt, onHand: 100));
            return id;
        }

        Order AddOrder(Guid store, OrderItem[] items, DateTime? expiry = null)
        {
            var order = new Order(Guid.NewGuid(), store, resources.Staff.Id, CreatedAt, expiry ?? CreatedAt.AddMinutes(15), items);
            db.Orders.Add(order);
            return order;
        }

        async Task<(Guid Product, long Units, decimal Sales)[]> ReadRowsAsync(string path)
        {
            using var response = await api.SendAsync(HttpMethod.Get, path, token, ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return body.RootElement.EnumerateArray().Select(row => (row.GetProperty("productId").GetGuid(),
                row.GetProperty("unitsSold").GetInt64(), row.GetProperty("completedSalesUsd").GetDecimal())).ToArray();
        }
    });

    [Fact]
    public Task TopProductsValidatesLimitsAndRequiresAccessToEveryStore() => RunAsync(async (db, api, ct) =>
    {
        var resources = await SeedStoreResourcesAsync(db, ct);
        var token = api.Token(resources.Staff.IdentitySubject);
        var to = CreatedAt.AddMinutes(5);
        var allowed = AnalyticsPath(TopProductsRoute, CreatedAt, to, resources.North.Id);
        using var anonymous = await api.SendAsync(HttpMethod.Get, allowed, null, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var denied = await api.SendAsync(HttpMethod.Get,
            AnalyticsPath(TopProductsRoute, CreatedAt, to, resources.North.Id, resources.South.Id), token, ct);
        await AssertForbiddenAsync(denied, ct);

        foreach (var invalid in new[] { "", "0", "101", "1.5" })
        {
            using var response = await api.SendAsync(HttpMethod.Get, $"{allowed}&limit={invalid}", token, ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            Assert.True(body.RootElement.GetProperty("errors").TryGetProperty("limit", out _));
        }

        using var maximum = await api.SendAsync(HttpMethod.Get, $"{allowed}&limit=100", token, ct);
        Assert.Equal(HttpStatusCode.OK, maximum.StatusCode);
        using var reversed = await api.SendAsync(HttpMethod.Get,
            AnalyticsPath(TopProductsRoute, to, CreatedAt, resources.North.Id), token, ct);
        Assert.Equal(HttpStatusCode.BadRequest, reversed.StatusCode);
    });
}
