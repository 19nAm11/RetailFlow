using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Application.Access;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Infrastructure.Persistence.Entities;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    private const string AdjustmentsRoute = "/api/v1/inventory/adjustments";

    [Fact]
    public Task ReceiptReturnsTheCommittedMovementAndScopedLocation() => RunAsync(async (db, api, ct) =>
    {
        var fixture = await SeedInventoryAsync(db, ct);
        db.StoreMemberships.Add(Membership(fixture.Manager, fixture.OtherStore, StoreRoles.Manager));
        db.Inventory.Add(new InventoryBalance(fixture.Store.Id, fixture.Product.Id, CreatedAt, onHand: 8, reserved: 3));
        await db.SaveChangesAsync(ct);
        var token = api.Token(fixture.Manager.IdentitySubject);

        using var response = await api.SendAsync(HttpMethod.Post, AdjustmentsRoute, token, ct,
            fixture.Input with { Reason = "  Supplier shipment RF-42  " });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var body = document.RootElement;
        var movementId = body.GetProperty("id").GetGuid();
        Assert.Equal(fixture.Store.Id, body.GetProperty("storeId").GetGuid());
        Assert.Equal(fixture.Product.Id, body.GetProperty("productId").GetGuid());
        Assert.Equal("RECEIPT-001", body.GetProperty("sku").GetString());
        Assert.Equal("receipt", body.GetProperty("kind").GetString());
        Assert.Equal("Supplier shipment RF-42", body.GetProperty("reason").GetString());
        Assert.Equal("user", body.GetProperty("actor").GetProperty("kind").GetString());
        Assert.Equal(fixture.Manager.Id, body.GetProperty("actor").GetProperty("userId").GetGuid());
        Assert.Equal(8, body.GetProperty("before").GetProperty("onHand").GetInt32());
        Assert.Equal(13, body.GetProperty("after").GetProperty("onHand").GetInt32());
        Assert.Equal(3, body.GetProperty("after").GetProperty("reserved").GetInt32());
        Assert.Equal(10, body.GetProperty("after").GetProperty("available").GetInt32());

        var movement = await db.InventoryMovements.AsNoTracking().SingleAsync(ct);
        Assert.Equal(movementId, movement.Id);
        Assert.Equal(fixture.Manager.Id, movement.ActorUserId);
        Assert.Equal(Guid.Parse(Assert.Single(response.Headers.GetValues("X-Correlation-ID"))), movement.CorrelationId);
        Assert.Equal(InventoryMovementKind.Receipt, movement.Kind);
        var balance = await db.Inventory.AsNoTracking().SingleAsync(ct);
        Assert.Equal((13, 3), (balance.OnHand, balance.Reserved));
        Assert.Equal(movement.EventId, (await db.OutboxEvents.AsNoTracking().SingleAsync(ct)).EventId);

        Assert.NotNull(response.Headers.Location);
        var location = response.Headers.Location.ToString();
        Assert.EndsWith($"{StoreCollection}/{fixture.Store.Id}/inventory-movements/{movementId}", location, StringComparison.Ordinal);
        using var linked = await api.SendAsync(HttpMethod.Get, location, token, ct);
        Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
        using var found = JsonDocument.Parse(await linked.Content.ReadAsStringAsync(ct));
        Assert.True(JsonElement.DeepEquals(body, found.RootElement));
        using var wrongStore = await api.SendAsync(HttpMethod.Get, $"{StoreCollection}/{fixture.OtherStore.Id}/inventory-movements/{movementId}", token, ct);
        await AssertContractProblemAsync(wrongStore, HttpStatusCode.NotFound, ct);
        using var viewer = await api.SendAsync(HttpMethod.Get, location, api.Token(fixture.Viewer.IdentitySubject), ct);
        await AssertContractProblemAsync(viewer, HttpStatusCode.Forbidden, ct);
    });

    [Fact]
    public Task ReceiptRejectsUnauthorizedStoresAndInvalidInputs() => RunAsync(async (db, api, ct) =>
    {
        var fixture = await SeedInventoryAsync(db, ct);
        var token = api.Token(fixture.Manager.IdentitySubject);
        await ExpectAsync(HttpStatusCode.Unauthorized, null, fixture.Input);
        await ExpectAsync(HttpStatusCode.Forbidden, api.Token(fixture.Viewer.IdentitySubject), fixture.Input);
        await ExpectAsync(HttpStatusCode.Forbidden, api.Token(fixture.Associate.IdentitySubject), fixture.Input);
        await ExpectAsync(HttpStatusCode.Forbidden, api.Token(fixture.Admin.IdentitySubject, mfa: true), fixture.Input);
        await ExpectAsync(HttpStatusCode.Forbidden, token, fixture.Input with { StoreId = fixture.OtherStore.Id });
        await ExpectAsync(HttpStatusCode.Forbidden, token, fixture.Input with { StoreId = Guid.NewGuid() });
        await ExpectAsync(HttpStatusCode.NotFound, token, fixture.Input with { ProductId = Guid.NewGuid() });

        foreach (var invalid in new[]
                 {
                     fixture.Input with { StoreId = Guid.Empty }, fixture.Input with { ProductId = Guid.Empty },
                     fixture.Input with { Kind = "transfer" }, fixture.Input with { QuantityDelta = 0 },
                     fixture.Input with { QuantityDelta = -1 }, fixture.Input with { Reason = "  " },
                     fixture.Input with { Reason = new string('x', InventoryMovement.MaxReasonLength + 1) },
                     fixture.Input with { Reason = "Invalid\0reason" }
                 })
        {
            await ExpectAsync(HttpStatusCode.BadRequest, token, invalid);
        }

        await ExpectAsync(HttpStatusCode.BadRequest, token, new
        {
            fixture.Input.StoreId,
            fixture.Input.ProductId,
            fixture.Input.Kind,
            fixture.Input.QuantityDelta
        });
        await ExpectAsync(HttpStatusCode.BadRequest, token, new
        {
            fixture.Input.StoreId,
            fixture.Input.ProductId,
            fixture.Input.Kind,
            QuantityDelta = 2.5,
            fixture.Input.Reason
        });

        fixture.Store.SetActive(false, CreatedAt.AddMinutes(1));
        await db.SaveChangesAsync(ct);
        await ExpectAsync(HttpStatusCode.Forbidden, token, fixture.Input);
        Assert.False(await db.Inventory.AnyAsync(ct));
        Assert.False(await db.InventoryMovements.AnyAsync(ct));
        Assert.False(await db.OutboxEvents.AnyAsync(ct));

        async Task ExpectAsync(HttpStatusCode expected, string? bearer, object request)
        {
            using var response = await api.SendAsync(HttpMethod.Post, AdjustmentsRoute, bearer, ct, request);
            await AssertContractProblemAsync(response, expected, ct);
        }
    });

    [Fact]
    public Task ConcurrentReceiptRequestsCommitBothDeltasAndRespectTheQuantityLimit()
    {
        var initialization = new InventoryWriteProbe(InventoryWriteProbe.InitializeBalance, expectedAttempts: 2);
        return RunAsync(async (db, api, ct) =>
        {
            var fixture = await SeedInventoryAsync(db, ct);
            var token = api.Token(fixture.Manager.IdentitySubject);
            var receipts = await Task.WhenAll(api.SendAsync(HttpMethod.Post, AdjustmentsRoute, token, ct, fixture.Input),
                api.SendAsync(HttpMethod.Post, AdjustmentsRoute, token, ct, fixture.Input with { QuantityDelta = int.MaxValue - 5 }));
            using var first = receipts[0];
            using var second = receipts[1];
            Assert.All(receipts, response => Assert.Equal(HttpStatusCode.Created, response.StatusCode));
            Assert.Equal(2, initialization.Attempts);
            using var overflow = await api.SendAsync(HttpMethod.Post, AdjustmentsRoute, token, ct, fixture.Input with { QuantityDelta = 1 });
            await AssertContractProblemAsync(overflow, HttpStatusCode.Conflict, ct, "inventory-balance-conflict");

            var balance = await db.Inventory.AsNoTracking().SingleAsync(ct);
            Assert.Equal((int.MaxValue, 0), (balance.OnHand, balance.Reserved));
            var ledger = await db.InventoryMovements.AsNoTracking().OrderBy(movement => movement.OnHandBefore).ToListAsync(ct);
            Assert.Equal(2, ledger.Count);
            Assert.Equal(0, ledger[0].OnHandBefore);
            Assert.Equal(ledger[0].OnHandAfter, ledger[1].OnHandBefore);
            Assert.Equal(int.MaxValue, ledger[1].OnHandAfter);
            Assert.Equal(2, await db.OutboxEvents.CountAsync(ct));
        }, initialization);
    }

    [Fact]
    public Task ReceiptRollsBackBalanceMovementAndOutboxWhenCommitFails() => RunAsync(async (db, api, ct) =>
    {
        var fixture = await SeedInventoryAsync(db, ct);
        await RejectMovementCommitAsync(db, ct);
        var token = api.Token(fixture.Manager.IdentitySubject);

        using var rejected = await api.SendAsync(HttpMethod.Post, AdjustmentsRoute, token, ct, fixture.Input);

        await AssertContractProblemAsync(rejected, HttpStatusCode.InternalServerError, ct, "internal-error");
        Assert.DoesNotContain("Injected movement failure", await rejected.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
        Assert.False(await db.Inventory.AnyAsync(ct));
        Assert.False(await db.InventoryMovements.AnyAsync(ct));
        Assert.False(await db.OutboxEvents.AnyAsync(ct));
        await AllowMovementCommitAsync(db, ct);
        using var recovered = await api.SendAsync(HttpMethod.Post, AdjustmentsRoute, token, ct, fixture.Input);
        Assert.Equal(HttpStatusCode.Created, recovered.StatusCode);
        Assert.Equal(5, (await db.Inventory.SingleAsync(ct)).OnHand);
        Assert.Equal(1, await db.InventoryMovements.CountAsync(ct));
        Assert.Equal(1, await db.OutboxEvents.CountAsync(ct));
    });

    private static Task<int> RejectMovementCommitAsync(RetailFlowDbContext db, CancellationToken ct) => db.Database.ExecuteSqlRawAsync("""
        CREATE FUNCTION retailflow.test_reject_movement() RETURNS trigger LANGUAGE plpgsql AS $failure$
        BEGIN
            RAISE EXCEPTION 'Injected movement failure at commit' USING ERRCODE = '23514';
            RETURN NEW;
        END;
        $failure$;
        CREATE CONSTRAINT TRIGGER test_reject_movement AFTER INSERT ON retailflow.inventory_movements
            DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION retailflow.test_reject_movement();
        """, ct);

    private static Task<int> AllowMovementCommitAsync(RetailFlowDbContext db, CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync("DROP TRIGGER test_reject_movement ON retailflow.inventory_movements", ct);

    private static async Task<InventoryFixture> SeedInventoryAsync(RetailFlowDbContext db, CancellationToken ct)
    {
        var store = MakeStore("RECEIPTS");
        var other = MakeStore("OTHER");
        var product = new Product(SeedId.Product("RECEIPT-001"), "RECEIPT-001", "Receipt product", null, 1m, CreatedAt);
        var manager = User("receipt-manager");
        var associate = User("receipt-associate");
        var viewer = User("receipt-viewer");
        var admin = User("receipt-admin", isAdmin: true);
        db.AddRange(store, other, product, manager, associate, viewer, admin,
            Membership(manager, store, StoreRoles.Manager), Membership(associate, store, StoreRoles.Associate), Membership(viewer, store, StoreRoles.Viewer));
        await db.SaveChangesAsync(ct);
        return new InventoryFixture(store, other, product, manager, associate, viewer, admin,
            new ReceiptInput(store.Id, product.Id, "receipt", 5, "Supplier shipment"));
    }

    private sealed record ReceiptInput(Guid StoreId, Guid ProductId, string Kind, int QuantityDelta, string Reason);

    private sealed record InventoryFixture(Store Store, Store OtherStore, Product Product, UserAccount Manager, UserAccount Associate,
        UserAccount Viewer, UserAccount Admin, ReceiptInput Input);
}
