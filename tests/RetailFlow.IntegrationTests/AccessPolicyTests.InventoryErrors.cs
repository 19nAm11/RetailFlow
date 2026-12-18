using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Domain.Inventory;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Fact]
    public Task InventoryErrorContractCoversAuthenticationScopeAndMissingResourcesAcrossRoutes() => RunAsync(async (db, api, ct) =>
    {
        var fixture = await SeedInventoryAsync(db, ct);
        var manager = api.Token(fixture.Manager.IdentitySubject);
        var viewer = api.Token(fixture.Viewer.IdentitySubject);
        var requestedStore = fixture.Store.Id;
        var otherStore = fixture.OtherStore.Id;
        var unknown = Guid.NewGuid();
        var adjustment = new CorrectionInput(requestedStore, unknown, "correction", -1, "COUNT_LOSS");
        var threshold = new { reorderThreshold = 1 };
        string Movement(Guid store) => $"{StoreCollection}/{store}/inventory-movements/{unknown}";
        string Stock(Guid store) => InventoryDetailPath(store, unknown);
        string Legacy(Guid store) => $"{StoreCollection}/{store}/inventory/{unknown}";
        string Threshold(Guid store) => $"{InventoryDetailPath(store, fixture.Product.Id)}/reorder-threshold";
        string LowStock(Guid store) => $"{LowStockRoute}?storeId={store}";
        string History(Guid store) => $"{MovementHistoryRoute}?storeId={store}";

        var reads = new (string InScope, string OutOfScope, HttpStatusCode InScopeStatus)[]
        {
            (Stock(requestedStore), Stock(otherStore), HttpStatusCode.NotFound),
            (Legacy(requestedStore), Legacy(otherStore), HttpStatusCode.NotFound),
            (InventoryListPath(requestedStore), InventoryListPath(otherStore), HttpStatusCode.OK),
            (LowStock(requestedStore), LowStock(otherStore), HttpStatusCode.OK),
            (History(requestedStore), History(otherStore), HttpStatusCode.OK),
            (Movement(requestedStore), Movement(otherStore), HttpStatusCode.NotFound)
        };
        foreach (var (inScope, outOfScope, status) in reads)
        {
            await ExpectAsync(HttpMethod.Get, inScope, null, HttpStatusCode.Unauthorized);
            await ExpectAsync(HttpMethod.Get, outOfScope, manager, HttpStatusCode.Forbidden);
            await ExpectAsync(HttpMethod.Get, inScope, manager, status);
        }

        await ExpectAsync(HttpMethod.Get, Movement(requestedStore), viewer, HttpStatusCode.Forbidden);
        await ExpectAsync(HttpMethod.Get, History(requestedStore), viewer, HttpStatusCode.Forbidden);
        await ExpectAsync(HttpMethod.Get, Stock(Guid.NewGuid()), manager, HttpStatusCode.Forbidden);
        await ExpectAsync(HttpMethod.Get, "/api/v1/inventory/invalid/invalid", manager, HttpStatusCode.NotFound);

        await ExpectAsync(HttpMethod.Patch, Threshold(requestedStore), null, HttpStatusCode.Unauthorized, threshold);
        await ExpectAsync(HttpMethod.Patch, Threshold(otherStore), manager, HttpStatusCode.Forbidden, threshold);
        await ExpectAsync(HttpMethod.Patch, Threshold(requestedStore), manager, HttpStatusCode.NotFound, threshold);
        await ExpectAsync(HttpMethod.Post, AdjustmentsRoute, null, HttpStatusCode.Unauthorized, adjustment);
        await ExpectAsync(HttpMethod.Post, AdjustmentsRoute, manager, HttpStatusCode.Forbidden, adjustment with { StoreId = otherStore });
        await ExpectAsync(HttpMethod.Post, AdjustmentsRoute, manager, HttpStatusCode.NotFound, adjustment);

        async Task ExpectAsync(HttpMethod method, string path, string? token, HttpStatusCode status, object? body = null)
        {
            using var response = await api.SendAsync(method, path, token, ct, body);
            if (status == HttpStatusCode.OK)
            {
                Assert.Equal(status, response.StatusCode);
                using var page = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                Assert.Empty(page.RootElement.GetProperty("items").EnumerateArray());
                return;
            }

            await AssertContractProblemAsync(response, status, ct);
            if (status == HttpStatusCode.Unauthorized)
            {
                Assert.Contains(response.Headers.WwwAuthenticate, header => header.Scheme == "Bearer");
            }
        }
    });

    [Fact]
    public Task InventoryErrorContractValidatesScopedInputsBeforeLookingUpProducts() => RunAsync(async (db, api, ct) =>
    {
        var fixture = await SeedInventoryAsync(db, ct);
        var manager = api.Token(fixture.Manager.IdentitySubject);
        var unknown = Guid.NewGuid();
        var correction = new CorrectionInput(fixture.Store.Id, unknown, "correction", -1, "COUNT_LOSS");
        var receipt = fixture.Input with { ProductId = unknown };
        var lowStock = $"{LowStockRoute}?storeId={fixture.Store.Id}";
        var history = $"{MovementHistoryRoute}?storeId={fixture.Store.Id}";
        var balances = InventoryListPath(fixture.Store.Id);

        await ExpectValidationAsync(HttpMethod.Post, AdjustmentsRoute, "quantityDelta", correction with { QuantityDelta = 0 });
        await ExpectValidationAsync(HttpMethod.Post, AdjustmentsRoute, "quantityDelta", receipt with { QuantityDelta = -1 });
        await ExpectValidationAsync(HttpMethod.Post, AdjustmentsRoute, "reason", receipt with { Reason = " " });
        await ExpectValidationAsync(HttpMethod.Post, AdjustmentsRoute, "reasonCode", correction with { ReasonCode = "bad code" });
        await ExpectValidationAsync(HttpMethod.Patch, $"{InventoryDetailPath(fixture.Store.Id, unknown)}/reorder-threshold",
            "reorderThreshold", new { reorderThreshold = -1 });
        await ExpectValidationAsync(HttpMethod.Get, $"{balances}?limit=101", "limit");
        await ExpectValidationAsync(HttpMethod.Get, LowStockRoute, "storeId");
        await ExpectValidationAsync(HttpMethod.Get, $"{lowStock}&productId=bad", "productId");
        await ExpectValidationAsync(HttpMethod.Get, $"{history}&occurredBefore=bad", "occurredBefore");

        foreach (var list in new[] { $"{balances}?cursor=invalid", $"{lowStock}&cursor=invalid", $"{history}&cursor=invalid" })
        {
            using var invalidCursor = await api.SendAsync(HttpMethod.Get, list, manager, ct);
            await AssertContractProblemAsync(invalidCursor, HttpStatusCode.BadRequest, ct, "invalid-cursor");
        }

        using var invalidOtherAdjustment = await api.SendAsync(HttpMethod.Post, AdjustmentsRoute, manager, ct,
            correction with { StoreId = fixture.OtherStore.Id, Kind = "invalid" });
        await AssertContractProblemAsync(invalidOtherAdjustment, HttpStatusCode.Forbidden, ct);
        foreach (var forbidden in new[] { $"{LowStockRoute}?storeId={fixture.OtherStore.Id}&productId=bad",
                     $"{MovementHistoryRoute}?storeId={fixture.OtherStore.Id}&kind=invalid" })
        {
            using var response = await api.SendAsync(HttpMethod.Get, forbidden, manager, ct);
            await AssertContractProblemAsync(response, HttpStatusCode.Forbidden, ct);
        }

        using var malformed = await api.SendAsync(HttpMethod.Post, AdjustmentsRoute, manager, ct,
            new StringContent("{invalid-json", Encoding.UTF8, "application/json"));
        await AssertContractProblemAsync(malformed, HttpStatusCode.BadRequest, ct);
        using var unsupported = await api.SendAsync(HttpMethod.Post, AdjustmentsRoute, manager, ct,
            new StringContent("{}", Encoding.UTF8, "text/plain"));
        await AssertContractProblemAsync(unsupported, HttpStatusCode.UnsupportedMediaType, ct, "unsupported-media-type");
        using var oversized = await api.SendAsync(HttpMethod.Post, AdjustmentsRoute, manager, ct,
            new StringContent(new string('x', (64 * 1024) + 1), Encoding.UTF8, "application/json"));
        await AssertContractProblemAsync(oversized, HttpStatusCode.RequestEntityTooLarge, ct, "request-too-large");

        Assert.False(await db.Inventory.AnyAsync(ct));
        Assert.False(await db.InventoryMovements.AnyAsync(ct));

        async Task ExpectValidationAsync(HttpMethod method, string path, string field, object? body = null)
        {
            using var response = await api.SendAsync(method, path, manager, ct, body);
            await AssertContractProblemAsync(response, HttpStatusCode.BadRequest, ct);
            using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            Assert.Single(problem.RootElement.GetProperty("errors").GetProperty(field).EnumerateArray());
        }
    });

    [Fact]
    public Task InventoryErrorContractReportsStaleDatabaseWritesAndRollsBackBothMutations() => RunAsync(async (db, api, ct) =>
    {
        var fixture = await SeedInventoryAsync(db, ct);
        db.Inventory.Add(new InventoryBalance(fixture.Store.Id, fixture.Product.Id, CreatedAt, onHand: 10, reserved: 3));
        await db.SaveChangesAsync(ct);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION retailflow.test_skip_inventory_update() RETURNS trigger LANGUAGE plpgsql AS $conflict$
            BEGIN
                RETURN NULL;
            END;
            $conflict$;
            CREATE TRIGGER test_skip_inventory_update BEFORE UPDATE ON retailflow.inventory
                FOR EACH ROW EXECUTE FUNCTION retailflow.test_skip_inventory_update();
            """, ct);
        var manager = api.Token(fixture.Manager.IdentitySubject);
        var thresholdPath = $"{InventoryDetailPath(fixture.Store.Id, fixture.Product.Id)}/reorder-threshold";

        using var threshold = await api.SendAsync(HttpMethod.Patch, thresholdPath, manager, ct, new { reorderThreshold = 5 });
        await AssertContractProblemAsync(threshold, HttpStatusCode.Conflict, ct, "inventory-update-conflict");
        using var adjustment = await api.SendAsync(HttpMethod.Post, AdjustmentsRoute, manager, ct, fixture.Input);
        await AssertContractProblemAsync(adjustment, HttpStatusCode.Conflict, ct, "inventory-update-conflict");
        Assert.NotEqual(threshold.Headers.GetValues("X-Correlation-ID").Single(), adjustment.Headers.GetValues("X-Correlation-ID").Single());
        Assert.DoesNotContain("test_skip_inventory_update", await adjustment.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
        var saved = await db.Inventory.AsNoTracking().SingleAsync(ct);
        Assert.Equal((10, 3, 0, CreatedAt), (saved.OnHand, saved.Reserved, saved.ReorderThreshold, saved.UpdatedAtUtc));
        Assert.False(await db.InventoryMovements.AnyAsync(ct));
        Assert.False(await db.OutboxEvents.AnyAsync(ct));

        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER test_skip_inventory_update ON retailflow.inventory", ct);
        using var retry = await api.SendAsync(HttpMethod.Post, AdjustmentsRoute, manager, ct, fixture.Input);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
    });
}
