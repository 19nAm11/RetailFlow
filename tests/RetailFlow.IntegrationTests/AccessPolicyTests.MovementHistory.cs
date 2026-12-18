using System.Globalization;
using System.Net;
using System.Text.Json;
using RetailFlow.Application.Access;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Infrastructure.Persistence;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    private const string MovementHistoryRoute = "/api/v1/inventory/movements";

    [Fact]
    public Task MovementHistoryFiltersAndAuditsDeactivatedProducts() => RunAsync(async (db, api, ct) =>
    {
        var (fixture, rows) = await SeedMovementHistoryAsync(db, ct);
        var token = api.Token(fixture.Manager.IdentitySubject);
        Assert.False(fixture.Product.IsActive);
        var path = $"{MovementHistoryRoute}?storeId={fixture.Store.Id}";
        var page = await ReadMovementPageAsync(api, path, token, ct);
        Assert.Equal(new[] { rows[3].Id, rows[2].Id, rows[1].Id, rows[4].Id, rows[0].Id }, MovementIds(page.Items));
        Assert.Null(page.Cursor);

        var productPath = $"{path}&productId={fixture.Product.Id}";
        var rangePath = $"{productPath}&occurredFrom={MovementTime(rows[1].OccurredAtUtc)}&occurredBefore={MovementTime(rows[3].OccurredAtUtc)}";
        var range = await ReadMovementPageAsync(api, rangePath, token, ct);
        Assert.Equal(new[] { rows[2].Id, rows[1].Id }, MovementIds(range.Items));
        var correction = Assert.Single((await ReadMovementPageAsync(api, $"{rangePath}&kind=correction", token, ct)).Items);
        Assert.Equal(rows[1].Id, correction.GetProperty("id").GetGuid());
        Assert.Equal(fixture.Product.Sku, correction.GetProperty("sku").GetString());
        Assert.Equal(rows[1].CorrelationId, correction.GetProperty("correlationId").GetGuid());
        Assert.Equal(rows[1].OccurredAtUtc, correction.GetProperty("occurredAt").GetDateTime());
        Assert.Equal("CYCLE_COUNT", correction.GetProperty("reasonCode").GetString());
        Assert.Equal("CYCLE_COUNT", correction.GetProperty("reason").GetString());
        Assert.Equal(-2, correction.GetProperty("onHandDelta").GetInt32());
        Assert.Equal(0, correction.GetProperty("reservedDelta").GetInt32());
        Assert.Equal(13, correction.GetProperty("before").GetProperty("onHand").GetInt32());
        Assert.Equal(11, correction.GetProperty("after").GetProperty("onHand").GetInt32());
        Assert.Equal(fixture.Manager.Id, correction.GetProperty("actor").GetProperty("userId").GetGuid());
        Assert.Equal(new[] { "kind", "userId" }, correction.GetProperty("actor").EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal));

        var cancel = Assert.Single((await ReadMovementPageAsync(api, $"{productPath}&kind=cancel", token, ct)).Items);
        Assert.Equal(rows[2].Id, cancel.GetProperty("id").GetGuid());
        Assert.Equal("cancel", cancel.GetProperty("kind").GetString());
        var expiry = Assert.Single((await ReadMovementPageAsync(api, $"{productPath}&kind=expire", token, ct)).Items);
        Assert.Equal(rows[3].Id, expiry.GetProperty("id").GetGuid());
        Assert.Equal("expire", expiry.GetProperty("kind").GetString());
        Assert.Equal(-1, expiry.GetProperty("reservedDelta").GetInt32());
        Assert.Equal("worker", expiry.GetProperty("actor").GetProperty("kind").GetString());
        Assert.Equal("reservation-expiry", expiry.GetProperty("actor").GetProperty("name").GetString());
        Assert.Equal(new[] { "kind", "name" }, expiry.GetProperty("actor").EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal));

        var receipt = Assert.Single((await ReadMovementPageAsync(api, $"{productPath}&kind=receipt", token, ct)).Items);
        Assert.Equal("Shipment received", receipt.GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, receipt.GetProperty("reasonCode").ValueKind);
        Assert.Equal(3, receipt.GetProperty("onHandDelta").GetInt32());
        Assert.Empty((await ReadMovementPageAsync(api, $"{path}&orderId={Guid.NewGuid()}", token, ct)).Items);
    });

    [Fact]
    public Task MovementHistoryPaginatesAcrossTimestampTiesAndBindsCursorsToScope() => RunAsync(async (db, api, ct) =>
    {
        var (fixture, rows) = await SeedMovementHistoryAsync(db, ct);
        var otherManager = User("second-audit-manager");
        db.AddRange(otherManager, Membership(otherManager, fixture.Store, StoreRoles.Manager),
            Membership(fixture.Manager, fixture.OtherStore, StoreRoles.Manager));
        await db.SaveChangesAsync(ct);
        var token = api.Token(fixture.Manager.IdentitySubject);
        var path = $"{MovementHistoryRoute}?storeId={fixture.Store.Id}&productId={fixture.Product.Id}&limit=2";

        var first = await ReadMovementPageAsync(api, path, token, ct);
        Assert.Equal(new[] { rows[3].Id, rows[2].Id }, MovementIds(first.Items));
        var last = await ReadMovementPageAsync(api, MovementNextPage(path, first.Cursor), token, ct);
        Assert.Equal(new[] { rows[1].Id, rows[0].Id }, MovementIds(last.Items));
        Assert.Null(last.Cursor);

        var oldest = $"{path}&sort=occurredAt";
        var oldestFirst = await ReadMovementPageAsync(api, oldest, token, ct);
        Assert.Equal(new[] { rows[0].Id, rows[1].Id }, MovementIds(oldestFirst.Items));
        var oldestLast = await ReadMovementPageAsync(api, MovementNextPage(oldest, oldestFirst.Cursor), token, ct);
        Assert.Equal(new[] { rows[2].Id, rows[3].Id }, MovementIds(oldestLast.Items));
        Assert.Null(oldestLast.Cursor);

        foreach (var changed in new[] { oldest, $"{path}&kind=receipt", $"{path}&occurredFrom={MovementTime(rows[0].OccurredAtUtc)}",
                     path.Replace(fixture.Store.Id.ToString(), fixture.OtherStore.Id.ToString(), StringComparison.Ordinal),
                     path.Replace("limit=2", "limit=3", StringComparison.Ordinal) })
        {
            using var response = await api.SendAsync(HttpMethod.Get, MovementNextPage(changed, first.Cursor), token, ct);
            await AssertContractProblemAsync(response, HttpStatusCode.BadRequest, ct, "invalid-cursor");
        }

        using var wrongActor = await api.SendAsync(HttpMethod.Get, MovementNextPage(path, first.Cursor), api.Token(otherManager.IdentitySubject), ct);
        await AssertContractProblemAsync(wrongActor, HttpStatusCode.BadRequest, ct, "invalid-cursor");
    });

    [Fact]
    public Task MovementHistoryRequiresStoreAuditAccessAndValidFilters() => RunAsync(async (db, api, ct) =>
    {
        var fixture = await SeedInventoryAsync(db, ct);
        var path = $"{MovementHistoryRoute}?storeId={fixture.Store.Id}";
        var manager = api.Token(fixture.Manager.IdentitySubject);
        var admin = api.Token(fixture.Admin.IdentitySubject, mfa: true);
        await ExpectStatusAsync(path, null, HttpStatusCode.Unauthorized);
        await ExpectStatusAsync(path, api.Token("unknown-auditor"), HttpStatusCode.Forbidden);
        await ExpectStatusAsync(path, api.Token(fixture.Viewer.IdentitySubject), HttpStatusCode.Forbidden);
        await ExpectStatusAsync(path, api.Token(fixture.Associate.IdentitySubject), HttpStatusCode.Forbidden);
        await ExpectStatusAsync(path, api.Token(fixture.Admin.IdentitySubject), HttpStatusCode.Forbidden);
        await ExpectStatusAsync($"{MovementHistoryRoute}?storeId={fixture.OtherStore.Id}", manager, HttpStatusCode.Forbidden);
        await ExpectStatusAsync($"{MovementHistoryRoute}?storeId={Guid.NewGuid()}", admin, HttpStatusCode.Forbidden);
        await ExpectStatusAsync(MovementHistoryRoute, manager, HttpStatusCode.BadRequest);
        await ExpectStatusAsync($"{MovementHistoryRoute}?storeId=invalid", manager, HttpStatusCode.BadRequest);

        foreach (var invalid in new[] { $"productId={Guid.Empty}", "orderId=", "kind=release", "sort=sku", "limit=101", "limit=0",
                     "occurredFrom=2026-01-01", "occurredBefore=2026-01-01T00:00:00%2B01:00",
                     "occurredFrom=2026-01-01T00:00:00Z&occurredBefore=2026-01-01T00:00:00Z",
                     "occurredFrom=2026-01-02T00:00:00Z&occurredBefore=2026-01-01T00:00:00Z", "offset=1" })
        {
            await ExpectStatusAsync($"{path}&{invalid}", manager, HttpStatusCode.BadRequest);
        }

        fixture.Store.SetActive(false, CreatedAt.AddMinutes(1));
        await db.SaveChangesAsync(ct);
        await ExpectStatusAsync(path, manager, HttpStatusCode.Forbidden);
        var page = await ReadMovementPageAsync(api, path, admin, ct);
        Assert.Empty(page.Items);
        Assert.Null(page.Cursor);

        async Task ExpectStatusAsync(string link, string? token, HttpStatusCode expected)
        {
            using var response = await api.SendAsync(HttpMethod.Get, link, token, ct);
            await AssertContractProblemAsync(response, expected, ct);
        }
    });

    private static async Task<(InventoryFixture Fixture, InventoryMovement[] Rows)> SeedMovementHistoryAsync(RetailFlowDbContext db, CancellationToken ct)
    {
        var fixture = await SeedInventoryAsync(db, ct);
        var secondary = new Product(Guid.NewGuid(), "AUDIT-SECOND", "Secondary product", null, 2m, CreatedAt);
        var balance = new InventoryBalance(fixture.Store.Id, fixture.Product.Id, CreatedAt, onHand: 10, reserved: 4);
        var secondaryBalance = new InventoryBalance(fixture.Store.Id, secondary.Id, CreatedAt);
        var otherBalance = new InventoryBalance(fixture.OtherStore.Id, fixture.Product.Id, CreatedAt);
        db.AddRange(secondary, balance, secondaryBalance, otherBalance);
        await db.SaveChangesAsync(ct);

        var receipt = await AddAsync(balance, 1, InventoryMovementKind.Receipt, 3, 1, "Shipment received");
        var correction = await AddAsync(balance, 2, InventoryMovementKind.Correction, -2, 2, "CYCLE_COUNT");
        var cancel = await AddAsync(balance, 3, InventoryMovementKind.Release, 1, 2);
        var expire = await AddAsync(balance, 4, InventoryMovementKind.Release, 1, 3, worker: "reservation-expiry");
        var alternate = await AddAsync(secondaryBalance, 5, InventoryMovementKind.Receipt, 4, 1, "Secondary shipment");
        await AddAsync(otherBalance, 6, InventoryMovementKind.Receipt, 8, 4, "Other store shipment");
        fixture.Product.SetActive(false, CreatedAt.AddMinutes(5));
        await db.SaveChangesAsync(ct);
        return (fixture, [receipt, correction, cancel, expire, alternate]);

        async Task<InventoryMovement> AddAsync(InventoryBalance target, int id, InventoryMovementKind kind, int quantity,
            int minute, string? reason = null, string? worker = null)
        {
            var movement = target.ApplyMovement(new Guid(id, 0, 0, new byte[8]), kind, quantity, reason, Guid.NewGuid(),
                CreatedAt.AddMinutes(minute), worker is null ? fixture.Manager.Id : null, worker);
            await db.SaveChangesAsync(ct);
            return movement;
        }
    }

    private static string MovementTime(DateTime time) => time.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static IEnumerable<Guid> MovementIds(JsonElement[] items) => items.Select(item => item.GetProperty("id").GetGuid());

    private static string MovementNextPage(string path, string? cursor)
    {
        Assert.NotNull(cursor);
        return $"{path}&cursor={Uri.EscapeDataString(cursor)}";
    }

    private static async Task<(JsonElement[] Items, string? Cursor)> ReadMovementPageAsync(PolicyApi api, string path, string token,
        CancellationToken ct)
    {
        using var response = await api.SendAsync(HttpMethod.Get, path, token, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var page = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return (page.RootElement.GetProperty("items").EnumerateArray().Select(item => item.Clone()).ToArray(),
            page.RootElement.GetProperty("nextCursor").GetString());
    }
}
