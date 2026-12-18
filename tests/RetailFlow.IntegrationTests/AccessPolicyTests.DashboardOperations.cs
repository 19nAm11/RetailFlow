using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Application.Access;
using RetailFlow.Infrastructure.Persistence;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Fact]
    public Task DashboardOperationsCountsOutstandingHoldsAndScopesLowStock() => RunAsync(async (db, api, ct) =>
    {
        var seed = await SeedStoreResourcesAsync(db, ct);
        var north = await db.Inventory.SingleAsync(row => row.StoreId == seed.North.Id, ct);
        var south = await db.Inventory.SingleAsync(row => row.StoreId == seed.South.Id, ct);
        north.SetReorderThreshold(5, CreatedAt);
        south.SetReorderThreshold(25, CreatedAt);
        await db.SaveChangesAsync(ct);

        const string path = "/api/v1/analytics/operations?storeIds=";
        var token = api.Token(seed.Staff.IdentitySubject);
        using var anonymous = await api.SendAsync(HttpMethod.Get, path + seed.North.Id, null, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var denied = await api.SendAsync(HttpMethod.Get, path + $"{seed.North.Id},{seed.South.Id}", token, ct);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        var single = await ReadAsync(path + seed.North.Id);
        Assert.Equal(1L, single.ActiveReservations);
        var boundary = Assert.Single(single.LowStock);
        Assert.Equal(seed.North.Id, boundary.StoreId);
        Assert.Equal(boundary.Available, boundary.ReorderThreshold);

        db.Add(Membership(seed.Staff, seed.South, StoreRoles.Viewer));
        Assert.True(seed.NorthOrder.Expire(seed.NorthOrder.ExpiresAtUtc));
        await db.SaveChangesAsync(ct);
        var combined = await ReadAsync(path + $"{seed.North.Id},{seed.South.Id}");
        Assert.Equal(1L, combined.ActiveReservations);
        Assert.Equal(new[] { seed.South.Id, seed.North.Id }, combined.LowStock.Select(row => row.StoreId));
        Assert.False(combined.HasMoreLowStock);

        async Task<DashboardOperations> ReadAsync(string route)
        {
            using var response = await api.SendAsync(HttpMethod.Get, route, token, ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            return (await response.Content.ReadFromJsonAsync<DashboardOperations>(ct))!;
        }
    });
}
