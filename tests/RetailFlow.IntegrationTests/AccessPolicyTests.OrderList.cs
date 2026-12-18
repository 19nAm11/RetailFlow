using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Application.Access;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Infrastructure.Persistence.Entities;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Fact]
    public Task OrderListCombinesFiltersAndLoadsOnlySummaryRows()
    {
        var sql = new ListQuerySql(command => command.Contains("FROM retailflow.orders", StringComparison.Ordinal));
        return RunAsync(async (db, api, ct) =>
        {
            var fixture = await SeedOrderListAsync(db, ct);
            var token = api.Token(fixture.Reader.IdentitySubject);
            var unfiltered = await ReadOrderPageAsync(api, OrdersRoute, token, ct);
            Assert.Equal(fixture.NorthOrders.Reverse().Select(order => order.Id), OrderIds(unfiltered.Items));
            Assert.Null(unfiltered.Cursor);

            var from = OrderQueryTime(fixture.NorthOrders[1].CreatedAtUtc);
            var before = OrderQueryTime(fixture.NorthOrders[4].CreatedAtUtc);
            var range = $"{OrdersRoute}?storeId={fixture.North.Id:D}&createdFrom={from}&createdBefore={before}&limit=100";
            var bounded = await ReadOrderPageAsync(api, range, token, ct);
            Assert.Equal(fixture.NorthOrders[1..4].Reverse().Select(order => order.Id), OrderIds(bounded.Items));

            var confirmed = await ReadOrderPageAsync(api, $"{range}&status=confirmed", token, ct);
            Assert.Equal(fixture.NorthOrders[1..3].Reverse().Select(order => order.Id), OrderIds(confirmed.Items));
            var row = confirmed.Items[0];
            Assert.Equal("confirmed", row.GetProperty("status").GetString());
            Assert.Equal(fixture.North.Id, row.GetProperty("storeId").GetGuid());
            Assert.Equal(fixture.NorthOrders[2].CreatedAtUtc, row.GetProperty("createdAt").GetDateTime());
            Assert.Equal(fixture.NorthOrders[2].ExpiresAtUtc, row.GetProperty("expiresAt").GetDateTime());
            Assert.Equal(fixture.NorthOrders[2].ClosedAtUtc, row.GetProperty("closedAt").GetDateTime());
            Assert.Equal(2.19m, row.GetProperty("totalAmount").GetDecimal());
            Assert.Equal("USD", row.GetProperty("currency").GetString());
            Assert.Equal(new[] { "closedAt", "createdAt", "currency", "expiresAt", "id", "status", "storeId", "totalAmount" },
                row.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));

            var empty = await ReadOrderPageAsync(api, $"{range}&status=expired", token, ct);
            Assert.Empty(empty.Items);
            Assert.Null(empty.Cursor);

            Assert.Equal(4, sql.Commands.Count);
            Assert.All(sql.Commands, command =>
            {
                Assert.Contains("LIMIT", command.Text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("order_items", command.Text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("stock_reservations", command.Text, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("total_amount", command.Text, StringComparison.OrdinalIgnoreCase);
            });
        }, sql);
    }

    [Theory]
    [InlineData("createdAt", false)]
    [InlineData("-createdAt", true)]
    public Task OrderListPaginatesAcrossTimestampTiesAndBindsTheCursor(string sort, bool descending) => RunAsync(async (db, api, ct) =>
    {
        var fixture = await SeedOrderListAsync(db, ct);
        var otherReader = User("second-order-reader");
        db.AddRange(otherReader, Membership(otherReader, fixture.North, StoreRoles.Viewer));
        await db.SaveChangesAsync(ct);
        var token = api.Token(fixture.Reader.IdentitySubject);
        var scope = $"{OrdersRoute}?storeId={fixture.North.Id:D}";
        var path = $"{scope}&sort={sort}&limit=2";
        var expected = (descending ? fixture.NorthOrders.Reverse() : fixture.NorthOrders).Select(order => order.Id).ToArray();
        var first = await ReadOrderPageAsync(api, path, token, ct);
        var second = await ReadOrderPageAsync(api, OrderNextPage(path, first.Cursor), token, ct);
        var last = await ReadOrderPageAsync(api, OrderNextPage(path, second.Cursor), token, ct);
        Assert.Equal(expected[..2], OrderIds(first.Items));
        Assert.Equal(expected[2..4], OrderIds(second.Items));
        Assert.Equal(expected[4..], OrderIds(last.Items));
        Assert.Null(last.Cursor);

        foreach (var changedPath in new[]
                 {
                     $"{scope}&sort={(descending ? "createdAt" : "-createdAt")}&limit=2", $"{path}&status=confirmed",
                     $"{path}&createdFrom={OrderQueryTime(CreatedAt)}", $"{scope}&sort={sort}&limit=1",
                     $"{OrdersRoute}?storeId={fixture.Empty.Id:D}&sort={sort}&limit=2", $"{OrdersRoute}?sort={sort}&limit=2"
                 })
        {
            using var response = await api.SendAsync(HttpMethod.Get, OrderNextPage(changedPath, first.Cursor), token, ct);
            await AssertContractProblemAsync(response, HttpStatusCode.BadRequest, ct, "invalid-cursor");
        }

        using var otherActor = await api.SendAsync(HttpMethod.Get, OrderNextPage(path, first.Cursor), api.Token(otherReader.IdentitySubject), ct);
        await AssertContractProblemAsync(otherActor, HttpStatusCode.BadRequest, ct, "invalid-cursor");
        using var tampered = await api.SendAsync(HttpMethod.Get, OrderNextPage(path, first.Cursor + "!"), token, ct);
        await AssertContractProblemAsync(tampered, HttpStatusCode.BadRequest, ct, "invalid-cursor");
    });

    [Fact]
    public Task OrderListRechecksStoreVisibilityAndReturnsEmptyPagesWhereAllowed() => RunAsync(async (db, api, ct) =>
    {
        var fixture = await SeedOrderListAsync(db, ct);
        var unassigned = User("unassigned-order-reader");
        var admin = User("order-list-admin", isAdmin: true);
        db.AddRange(unassigned, admin);
        await db.SaveChangesAsync(ct);
        var token = api.Token(fixture.Reader.IdentitySubject);
        var north = $"{OrdersRoute}?storeId={fixture.North.Id:D}&limit=1";
        var south = $"{OrdersRoute}?storeId={fixture.South.Id:D}";
        var empty = await ReadOrderPageAsync(api, $"{OrdersRoute}?storeId={fixture.Empty.Id:D}", token, ct);
        Assert.Empty(empty.Items);
        Assert.Null(empty.Cursor);
        Assert.Empty((await ReadOrderPageAsync(api, OrdersRoute, api.Token(unassigned.IdentitySubject), ct)).Items);

        using var noCredentials = await api.SendAsync(HttpMethod.Get, OrdersRoute, null, ct);
        await AssertContractProblemAsync(noCredentials, HttpStatusCode.Unauthorized, ct);
        using var crossStore = await api.SendAsync(HttpMethod.Get, south, token, ct);
        await AssertContractProblemAsync(crossStore, HttpStatusCode.Forbidden, ct);
        using var unknownStore = await api.SendAsync(HttpMethod.Get, $"{OrdersRoute}?storeId={Guid.NewGuid():D}",
            api.Token(admin.IdentitySubject, mfa: true), ct);
        await AssertContractProblemAsync(unknownStore, HttpStatusCode.Forbidden, ct);

        var first = await ReadOrderPageAsync(api, north, token, ct);
        var membership = await db.StoreMemberships.SingleAsync(row => row.UserId == fixture.Reader.Id && row.StoreId == fixture.North.Id, ct);
        membership.RevokedAt = CreatedAt.AddMinutes(1);
        await db.SaveChangesAsync(ct);
        using var revoked = await api.SendAsync(HttpMethod.Get, OrderNextPage(north, first.Cursor), token, ct);
        await AssertContractProblemAsync(revoked, HttpStatusCode.Forbidden, ct);
        Assert.Empty((await ReadOrderPageAsync(api, OrdersRoute, token, ct)).Items);

        fixture.South.SetActive(false, CreatedAt.AddMinutes(5));
        await db.SaveChangesAsync(ct);
        using var withoutMfa = await api.SendAsync(HttpMethod.Get, south, api.Token(admin.IdentitySubject), ct);
        await AssertContractProblemAsync(withoutMfa, HttpStatusCode.Forbidden, ct);
        var history = await ReadOrderPageAsync(api, south, api.Token(admin.IdentitySubject, mfa: true), ct);
        Assert.Equal(fixture.South.Id, Assert.Single(history.Items).GetProperty("storeId").GetGuid());
    });

    [Fact]
    public Task OrderListRejectsInvalidQueryParameters() => RunAsync(async (db, api, ct) =>
    {
        var fixture = await SeedOrderListAsync(db, ct);
        var token = api.Token(fixture.Reader.IdentitySubject);
        foreach (var invalid in new[]
                 {
                     "storeId=bad", $"storeId={Guid.Empty:D}", "storeId=", "status=", "status=pending", "status=1",
                     "createdFrom=2026-01-01", "createdFrom=2026-01-01T00:00:00", "createdFrom=2026-01-01T00:00:00.1234567Z",
                     "createdBefore=2026-01-01T01:00:00%2B01:00", "createdBefore=",
                     "createdFrom=2026-01-02T00:00:00Z&createdBefore=2026-01-02T00:00:00Z",
                     "createdFrom=2026-01-03T00:00:00Z&createdBefore=2026-01-02T00:00:00Z",
                     "sort=status", "limit=0", "limit=101", "limit=1.0", "offset=2", "limit=1&limit=2"
                 })
        {
            using var response = await api.SendAsync(HttpMethod.Get, $"{OrdersRoute}?{invalid}", token, ct);
            await AssertContractProblemAsync(response, HttpStatusCode.BadRequest, ct);
        }

        using var invalidCursor = await api.SendAsync(HttpMethod.Get, $"{OrdersRoute}?cursor=invalid", token, ct);
        await AssertContractProblemAsync(invalidCursor, HttpStatusCode.BadRequest, ct, "invalid-cursor");
    });

    private static async Task<OrderListFixture> SeedOrderListAsync(RetailFlowDbContext db, CancellationToken ct)
    {
        var north = MakeStore("ORDERS-NORTH");
        var south = MakeStore("ORDERS-SOUTH");
        var empty = MakeStore("ORDERS-EMPTY");
        var reader = User("order-list-reader");
        var product = new Product(Guid.NewGuid(), "ORDER-LIST", "List product", null, 7.25m, CreatedAt);
        db.AddRange(north, south, empty, reader, product, Membership(reader, north, StoreRoles.Viewer),
            Membership(reader, empty, StoreRoles.Viewer), new InventoryBalance(north.Id, product.Id, CreatedAt, onHand: 10),
            new InventoryBalance(south.Id, product.Id, CreatedAt, onHand: 10));
        var orders = new[]
        {
            MakeOrder(north, 1, 1, OrderStatus.Reserved), MakeOrder(north, 2, 2, OrderStatus.Confirmed),
            MakeOrder(north, 3, 2, OrderStatus.Confirmed), MakeOrder(north, 4, 2, OrderStatus.Cancelled),
            MakeOrder(north, 5, 3, OrderStatus.Expired)
        };
        db.Orders.AddRange(orders);
        db.Orders.Add(MakeOrder(south, 6, 2, OrderStatus.Confirmed));
        await db.SaveChangesAsync(ct);
        return new OrderListFixture(north, south, empty, reader, orders);

        Order MakeOrder(Store store, int id, int minute, OrderStatus status)
        {
            var created = CreatedAt.AddMinutes(minute).AddTicks(10);
            var order = new Order(new Guid(id, 0, 0, new byte[8]), store.Id, reader.Id, created, created.AddMinutes(15),
                [new OrderItem(product.Id, 1, 2.19m)]);
            switch (status)
            {
                case OrderStatus.Confirmed: order.Confirm(reader.Id, created.AddMinutes(1)); break;
                case OrderStatus.Cancelled: order.Cancel(reader.Id, created.AddMinutes(1)); break;
                case OrderStatus.Expired: order.Expire(order.ExpiresAtUtc); break;
            }

            return order;
        }
    }

    private static async Task<(JsonElement[] Items, string? Cursor)> ReadOrderPageAsync(PolicyApi api, string path, string token,
        CancellationToken ct)
    {
        using var response = await api.SendAsync(HttpMethod.Get, path, token, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var page = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return (page.RootElement.GetProperty("items").EnumerateArray().Select(item => item.Clone()).ToArray(),
            page.RootElement.GetProperty("nextCursor").GetString());
    }

    private static string OrderQueryTime(DateTime time) => time.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);

    private static string OrderNextPage(string path, string? cursor) => $"{path}&cursor={Uri.EscapeDataString(Assert.IsType<string>(cursor))}";

    private static IEnumerable<Guid> OrderIds(JsonElement[] items) => items.Select(item => item.GetProperty("id").GetGuid());

    private sealed record OrderListFixture(Store North, Store South, Store Empty, UserAccount Reader, Order[] NorthOrders);
}
