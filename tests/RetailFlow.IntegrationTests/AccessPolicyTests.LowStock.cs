using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Application.Access;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using RetailFlow.Infrastructure.Persistence.Entities;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    private const string LowStockRoute = "/api/v1/inventory/low-stock";

    [Fact]
    public Task LowStockUsesInclusiveThresholdsAndPagesMatchingRecordedBalances() => RunAsync(async (db, api, ct) =>
    {
        var fixture = await SeedInventoryAsync(db, ct);
        (string Sku, string Name, int OnHand, int Reserved, int Threshold)[] rows =
        [
            ("STOCK-A", "Boundary kit", 10, 6, 4),
            ("STOCK-B", "Above threshold", 10, 5, 4),
            ("STOCK-C", "Below threshold", 10, 7, 4),
            ("STOCK-D", "Zero threshold with stock", 1, 0, 0),
            ("STOCK-E", "Zero threshold without stock", 3, 3, 0)
        ];
        var products = rows.Select(row => InventoryProduct(row.Sku, row.Name)).ToArray();
        var previousProduct = InventoryProduct("STOCK-F", "Inactive product");
        previousProduct.SetActive(false, CreatedAt);
        db.Products.AddRange(products);
        db.Products.AddRange(previousProduct, InventoryProduct("STOCK-G", "Catalog only"));
        db.Inventory.AddRange(rows.Select((row, index) => new InventoryBalance(fixture.Store.Id, products[index].Id, CreatedAt,
            onHand: row.OnHand, reserved: row.Reserved, reorderThreshold: row.Threshold)));
        db.Inventory.AddRange(new InventoryBalance(fixture.Store.Id, previousProduct.Id, CreatedAt),
            new InventoryBalance(fixture.OtherStore.Id, products[1].Id, CreatedAt));
        await db.SaveChangesAsync(ct);

        var token = api.Token(fixture.Viewer.IdentitySubject);
        var route = $"{LowStockRoute}?storeId={fixture.Store.Id}";
        var pagePath = $"{route}&limit=2";
        var first = await ReadInventoryPageAsync(api, pagePath, token, ct);
        Assert.Equal(new[] { "STOCK-A", "STOCK-C" }, InventorySkus(first.Items));
        var boundary = first.Items[0];
        Assert.Equal((10, 6, 4), InventoryQuantities(boundary));
        Assert.Equal(4, boundary.GetProperty("reorderThreshold").GetInt32());
        Assert.All(first.Items, row => Assert.True(row.GetProperty("isLowStock").GetBoolean()));
        var last = await ReadInventoryPageAsync(api, InventoryNextPage(pagePath, first.Cursor), token, ct);
        Assert.Equal(new[] { "STOCK-E", "STOCK-F" }, InventorySkus(last.Items));
        Assert.Equal((3, 3, 0), InventoryQuantities(last.Items[0]));
        Assert.Equal(0, last.Items[0].GetProperty("reorderThreshold").GetInt32());
        Assert.False(last.Items[1].GetProperty("isActive").GetBoolean());
        Assert.Null(last.Cursor);

        var filtered = await ReadInventoryPageAsync(api, $"{route}&productId={products[0].Id}&search=KIT&sku=%20stock-a%20", token, ct);
        Assert.Equal("STOCK-A", Assert.Single(InventorySkus(filtered.Items)));
        Assert.Empty((await ReadInventoryPageAsync(api, $"{route}&productId={products[1].Id}", token, ct)).Items);
        Assert.Equal(new[] { "STOCK-F", "STOCK-E", "STOCK-C", "STOCK-A" },
            InventorySkus((await ReadInventoryPageAsync(api, $"{route}&sort=-sku", token, ct)).Items));

        using var wrongList = await api.SendAsync(HttpMethod.Get,
            InventoryNextPage($"{InventoryListPath(fixture.Store.Id)}?limit=2", first.Cursor), token, ct);
        await AssertContractProblemAsync(wrongList, HttpStatusCode.BadRequest, ct, "invalid-cursor");
        using var changedFilter = await api.SendAsync(HttpMethod.Get, InventoryNextPage($"{pagePath}&search=threshold", first.Cursor), token, ct);
        await AssertContractProblemAsync(changedFilter, HttpStatusCode.BadRequest, ct, "invalid-cursor");
    });

    [Fact]
    public Task ReorderThresholdConfigurationAndReservationChangeLowStockWithoutChangingOnHand() => RunAsync(async (db, api, ct) =>
    {
        var fixture = await SeedInventoryAsync(db, ct);
        var balance = new InventoryBalance(fixture.Store.Id, fixture.Product.Id, CreatedAt, onHand: 10);
        db.Inventory.Add(balance);
        await db.SaveChangesAsync(ct);
        var token = api.Token(fixture.Manager.IdentitySubject);
        var stockPath = InventoryDetailPath(fixture.Store.Id, fixture.Product.Id);
        var lowPath = $"{LowStockRoute}?storeId={fixture.Store.Id}";

        using var configured = await api.SendAsync(HttpMethod.Patch, $"{stockPath}/reorder-threshold", token, ct, new { reorderThreshold = 5 });
        Assert.Equal(HttpStatusCode.NoContent, configured.StatusCode);
        var configuredBalance = await db.Inventory.AsNoTracking().SingleAsync(ct);
        Assert.Equal((10, 0, 5), (configuredBalance.OnHand, configuredBalance.Reserved, configuredBalance.ReorderThreshold));
        Assert.True(configuredBalance.UpdatedAtUtc > CreatedAt);
        Assert.Empty((await ReadInventoryPageAsync(api, lowPath, token, ct)).Items);
        Assert.False(await db.InventoryMovements.AnyAsync(ct));
        Assert.False(await db.OutboxEvents.AnyAsync(ct));

        db.Entry(balance).State = EntityState.Detached;
        var current = await db.Inventory.SingleAsync(ct);
        var reservedAt = configuredBalance.UpdatedAtUtc.AddSeconds(1);
        var order = new Order(Guid.NewGuid(), fixture.Store.Id, fixture.Manager.Id, reservedAt, reservedAt.AddMinutes(15),
            [new OrderItem(fixture.Product.Id, 5, fixture.Product.UnitPrice)]);
        var orderEvent = new OutboxEvent
        {
            EventId = Guid.NewGuid(),
            AggregateId = order.Id,
            StoreId = order.StoreId,
            OrderId = order.Id,
            EventType = "order.created",
            SchemaVersion = 1,
            Payload = "{}",
            CreatedAtUtc = reservedAt,
            DispatchAfterAtUtc = reservedAt
        };
        db.AddRange(order, new StockReservation(order, current), orderEvent);
        current.ApplyMovement(Guid.NewGuid(), InventoryMovementKind.Reserve, 5, null, Guid.NewGuid(), reservedAt,
            fixture.Manager.Id, orderId: order.Id, eventId: orderEvent.EventId);
        await db.SaveChangesAsync(ct);

        var low = Assert.Single((await ReadInventoryPageAsync(api, lowPath, token, ct)).Items);
        Assert.Equal((10, 5, 5), InventoryQuantities(low));
        Assert.Equal(5, low.GetProperty("reorderThreshold").GetInt32());
        Assert.Equal(StockReservationState.Active, (await db.StockReservations.SingleAsync(ct)).State);
        using var detail = await api.SendAsync(HttpMethod.Get, stockPath, token, ct);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        using var body = JsonDocument.Parse(await detail.Content.ReadAsStringAsync(ct));
        Assert.True(body.RootElement.GetProperty("isLowStock").GetBoolean());
        Assert.Equal(5, body.RootElement.GetProperty("reorderThreshold").GetInt32());

        using var reset = await api.SendAsync(HttpMethod.Patch, $"{stockPath}/reorder-threshold", token, ct, new { reorderThreshold = 0 });
        Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);
        Assert.Empty((await ReadInventoryPageAsync(api, lowPath, token, ct)).Items);
        var afterReset = await db.Inventory.AsNoTracking().SingleAsync(ct);
        Assert.Equal((10, 5, 0), (afterReset.OnHand, afterReset.Reserved, afterReset.ReorderThreshold));
        Assert.Equal(1, await db.InventoryMovements.CountAsync(ct));
        Assert.Equal(1, await db.OutboxEvents.CountAsync(ct));
    });

    [Fact]
    public Task ReorderThresholdAndLowStockEnforceScopeAndValidateRequests() => RunAsync(async (db, api, ct) =>
    {
        var fixture = await SeedInventoryAsync(db, ct);
        var unrecorded = InventoryProduct("UNRECORDED", "Catalog product");
        db.AddRange(unrecorded, new InventoryBalance(fixture.Store.Id, fixture.Product.Id, CreatedAt, onHand: 2));
        await db.SaveChangesAsync(ct);
        var manager = api.Token(fixture.Manager.IdentitySubject);
        var viewer = api.Token(fixture.Viewer.IdentitySubject);
        var path = $"{InventoryDetailPath(fixture.Store.Id, fixture.Product.Id)}/reorder-threshold";
        var lowPath = $"{LowStockRoute}?storeId={fixture.Store.Id}";
        var valid = new { reorderThreshold = 3 };

        await ExpectAsync(HttpMethod.Patch, path, null, HttpStatusCode.Unauthorized, valid);
        await ExpectAsync(HttpMethod.Patch, path, viewer, HttpStatusCode.Forbidden, valid);
        await ExpectAsync(HttpMethod.Patch, path, api.Token(fixture.Associate.IdentitySubject), HttpStatusCode.Forbidden, valid);
        await ExpectAsync(HttpMethod.Patch, path, api.Token(fixture.Admin.IdentitySubject, mfa: true), HttpStatusCode.Forbidden, valid);
        await ExpectAsync(HttpMethod.Patch, $"{InventoryDetailPath(fixture.OtherStore.Id, fixture.Product.Id)}/reorder-threshold", manager,
            HttpStatusCode.Forbidden, valid);
        await ExpectAsync(HttpMethod.Patch, $"{InventoryDetailPath(fixture.Store.Id, unrecorded.Id)}/reorder-threshold", manager,
            HttpStatusCode.NotFound, valid);
        await ExpectAsync(HttpMethod.Patch, $"{InventoryDetailPath(fixture.Store.Id, Guid.NewGuid())}/reorder-threshold", manager,
            HttpStatusCode.NotFound, valid);
        await ExpectAsync(HttpMethod.Patch, path, manager, HttpStatusCode.BadRequest, new { reorderThreshold = -1 });
        await ExpectAsync(HttpMethod.Patch, path, manager, HttpStatusCode.BadRequest, new { reorderThreshold = 1.5 });
        await ExpectAsync(HttpMethod.Patch, path, manager, HttpStatusCode.BadRequest, new { });

        await ExpectAsync(HttpMethod.Get, lowPath, null, HttpStatusCode.Unauthorized);
        await ExpectAsync(HttpMethod.Get, $"{LowStockRoute}?storeId={fixture.OtherStore.Id}", viewer, HttpStatusCode.Forbidden);
        await ExpectAsync(HttpMethod.Get, LowStockRoute, viewer, HttpStatusCode.BadRequest);
        foreach (var invalid in new[] { "productId=bad", "limit=0", "limit=101", "sort=-available" })
        {
            await ExpectAsync(HttpMethod.Get, $"{lowPath}&{invalid}", viewer, HttpStatusCode.BadRequest);
        }

        fixture.Store.SetActive(false, CreatedAt.AddMinutes(1));
        await db.SaveChangesAsync(ct);
        await ExpectAsync(HttpMethod.Patch, path, manager, HttpStatusCode.Forbidden, valid);
        await ExpectAsync(HttpMethod.Get, lowPath, viewer, HttpStatusCode.Forbidden);
        Assert.Equal(0, (await db.Inventory.AsNoTracking().SingleAsync(ct)).ReorderThreshold);

        async Task ExpectAsync(HttpMethod method, string link, string? token, HttpStatusCode status, object? body = null)
        {
            using var response = await api.SendAsync(method, link, token, ct, body);
            await AssertContractProblemAsync(response, status, ct);
        }
    });
}
