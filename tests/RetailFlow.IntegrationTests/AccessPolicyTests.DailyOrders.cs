using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http.Extensions;
using RetailFlow.Application.Access;
using RetailFlow.Domain.Orders;
using RetailFlow.Infrastructure.Persistence;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    private const string DailyOrdersRoute = "/api/v1/analytics/daily-orders";

    [Fact]
    public Task DailySalesUsesUtcConfirmationDaysAndFillsEmptyDates() => RunAsync(async (db, api, ct) =>
    {
        var resources = await SeedStoreResourcesAsync(db, ct);
        var from = DateOnly.FromDateTime(CreatedAt).AddDays(1);
        var start = from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var before = AddOrder();
        var included = AddOrder();
        var end = AddOrder();
        var cancelled = AddOrder();
        AddOrder();
        Assert.True(before.Confirm(resources.Staff.Id, start.AddTicks(-10)));
        Assert.True(included.Confirm(resources.Staff.Id, start));
        Assert.True(end.Confirm(resources.Staff.Id, start.AddDays(2)));
        Assert.True(cancelled.Cancel(resources.Staff.Id, start));
        await db.SaveChangesAsync(ct);

        var path = DailyOrdersPath(from, from.AddDays(2), resources.North.Id)
            .Replace("daily-orders", "daily-sales", StringComparison.Ordinal);
        var token = api.Token(resources.Staff.IdentitySubject);
        using var response = await api.SendAsync(HttpMethod.Get, $"{path}&includeEmpty=true", token, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal(new[] { new DailySalesTotals(from, 1, 14.37m), new DailySalesTotals(from.AddDays(1), 0, 0m) },
            (await response.Content.ReadFromJsonAsync<DailySalesTotals[]>(ct))!);
        using var denied = await api.SendAsync(HttpMethod.Get, path.Replace(resources.North.Id.ToString(), resources.South.Id.ToString(),
            StringComparison.Ordinal), token, ct);
        await AssertForbiddenAsync(denied, ct);
        using var tooLong = await api.SendAsync(HttpMethod.Get, DailyOrdersPath(from, from.AddDays(367), resources.North.Id)
            .Replace("daily-orders", "daily-sales", StringComparison.Ordinal), token, ct);
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);

        Order AddOrder()
        {
            var order = new Order(Guid.NewGuid(), resources.North.Id, resources.Staff.Id, start.AddDays(-1), start.AddDays(3),
                [new OrderItem(resources.Product.Id, 3, 4.79m)]);
            db.Orders.Add(order);
            return order;
        }
    });

    [Fact]
    public Task DailyOrdersUsesUtcCreationDatesAndReportsCurrentStatus() => RunAsync(async (db, api, ct) =>
    {
        var resources = await SeedStoreResourcesAsync(db, ct);
        db.StoreMemberships.Add(Membership(resources.Staff, resources.South, StoreRoles.Viewer));
        var midnight = CreatedAt.AddDays(1);
        var from = DateOnly.FromDateTime(midnight);
        var to = from.AddDays(3);
        AddOrder(resources.North.Id, midnight.AddTicks(-10));
        AddOrder(resources.North.Id, midnight);
        AddOrder(resources.South.Id, midnight.AddDays(1));
        AddOrder(resources.North.Id, midnight.AddDays(3));
        var confirmed = AddOrder(resources.North.Id, midnight);
        var cancelled = AddOrder(resources.North.Id, midnight.AddDays(1).AddTicks(-10));
        var expired = AddOrder(resources.North.Id, midnight.AddDays(2));
        await db.SaveChangesAsync(ct);

        Assert.True(confirmed.Confirm(resources.Staff.Id, midnight.AddDays(1)));
        Assert.True(cancelled.Cancel(resources.Staff.Id, midnight.AddDays(1)));
        Assert.True(expired.Expire(expired.ExpiresAtUtc));
        await db.SaveChangesAsync(ct);

        var north = DailyOrdersPath(from, to, resources.North.Id);
        var firstDay = new DailyOrderCounts(from, 1, 1, 1, 0);
        var thirdDay = new DailyOrderCounts(from.AddDays(2), 0, 0, 0, 1);
        Assert.Equal(new[] { firstDay, thirdDay }, await ReadDaysAsync(north));
        Assert.Equal(new[] { firstDay, new DailyOrderCounts(from.AddDays(1), 0, 0, 0, 0), thirdDay },
            await ReadDaysAsync($"{north}&includeEmpty=true"));
        Assert.Equal(new[] { firstDay, new DailyOrderCounts(from.AddDays(1), 1, 0, 0, 0), thirdDay },
            await ReadDaysAsync(DailyOrdersPath(from, to, resources.North.Id, resources.South.Id)));
        Assert.Equal(new[] { new DailyOrderCounts(to, 1, 0, 0, 0) },
            await ReadDaysAsync(DailyOrdersPath(to, to.AddDays(1), resources.North.Id)));

        var empty = DailyOrdersPath(to.AddDays(1), to.AddDays(3), resources.North.Id);
        Assert.Empty(await ReadDaysAsync($"{empty}&includeEmpty=false"));
        Assert.Equal(new[] { new DailyOrderCounts(to.AddDays(1), 0, 0, 0, 0), new DailyOrderCounts(to.AddDays(2), 0, 0, 0, 0) },
            await ReadDaysAsync($"{empty}&includeEmpty=true"));

        Order AddOrder(Guid store, DateTime createdAt)
        {
            var order = new Order(Guid.NewGuid(), store, resources.Staff.Id, createdAt, createdAt.AddDays(2),
                [new OrderItem(resources.Product.Id, 1, 1m)]);
            db.Orders.Add(order);
            return order;
        }

        async Task<DailyOrderCounts[]> ReadDaysAsync(string path)
        {
            using var response = await api.SendAsync(HttpMethod.Get, path, api.Token(resources.Staff.IdentitySubject), ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            return (await response.Content.ReadFromJsonAsync<DailyOrderCounts[]>(ct))!;
        }
    });

    [Fact]
    public Task DailyOrdersRequiresAccessToEveryStoreAndValidDates() => RunAsync(async (db, api, ct) =>
    {
        var resources = await SeedStoreResourcesAsync(db, ct);
        var from = DateOnly.FromDateTime(CreatedAt).AddDays(1);
        var to = from.AddDays(1);
        var token = api.Token(resources.Staff.IdentitySubject);
        var valid = DailyOrdersPath(from, to, resources.North.Id);
        using var anonymous = await api.SendAsync(HttpMethod.Get, valid, null, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        foreach (var deniedStore in new[] { resources.South.Id, Guid.NewGuid() })
        {
            using var denied = await api.SendAsync(HttpMethod.Get,
                $"{DailyOrdersPath(from, to, resources.North.Id, deniedStore)}&includeEmpty=true", token, ct);
            await AssertForbiddenAsync(denied, ct);
        }

        foreach (var invalid in new[] { DailyOrdersPath(from, from, resources.North.Id),
            DailyOrdersPath(from, from.AddDays(367), resources.North.Id), $"{valid}&includeEmpty=1",
            $"{DailyOrdersRoute}?storeIds={resources.North.Id}&from=2026-01-02T00:00:00Z&to=2026-01-03" })
        {
            using var response = await api.SendAsync(HttpMethod.Get, invalid, token, ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
    });

    private static string DailyOrdersPath(DateOnly from, DateOnly to, params Guid[] stores)
    {
        var query = new QueryBuilder
        {
            { "from", from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) },
            { "to", to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) },
            { "storeIds", string.Join(',', stores) }
        };
        return DailyOrdersRoute + query.ToQueryString();
    }
}
