using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Domain.Inventory;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Fact]
    public Task CorrectionsAuditBothDirectionsAndMayLeaveAllStockReserved() => RunAsync(async (db, api, ct) =>
    {
        var fixture = await SeedInventoryAsync(db, ct);
        db.Inventory.Add(new InventoryBalance(fixture.Store.Id, fixture.Product.Id, CreatedAt, onHand: 8, reserved: 3));
        await db.SaveChangesAsync(ct);
        var token = api.Token(fixture.Manager.IdentitySubject);
        var input = new CorrectionInput(fixture.Store.Id, fixture.Product.Id, "correction", 4, "COUNT_GAIN_2");

        using var gain = await api.SendAsync(HttpMethod.Post, AdjustmentsRoute, token, ct, input);
        Assert.Equal(HttpStatusCode.Created, gain.StatusCode);
        using var loss = await api.SendAsync(HttpMethod.Post, AdjustmentsRoute, token, ct, input with
        {
            QuantityDelta = -9,
            ReasonCode = "COUNT_LOSS"
        });
        Assert.Equal(HttpStatusCode.Created, loss.StatusCode);
        Assert.NotNull(loss.Headers.Location);
        using var history = await api.SendAsync(HttpMethod.Get, loss.Headers.Location.ToString(), token, ct);
        Assert.Equal(HttpStatusCode.OK, history.StatusCode);
        using var historyDocument = JsonDocument.Parse(await history.Content.ReadAsStringAsync(ct));
        using var lossDocument = JsonDocument.Parse(await loss.Content.ReadAsStringAsync(ct));
        var audited = historyDocument.RootElement;
        Assert.True(JsonElement.DeepEquals(lossDocument.RootElement, audited));
        Assert.Equal("correction", audited.GetProperty("kind").GetString());
        Assert.Equal("COUNT_LOSS", audited.GetProperty("reason").GetString());
        Assert.Equal(fixture.Manager.Id, audited.GetProperty("actor").GetProperty("userId").GetGuid());
        Assert.Equal(12, audited.GetProperty("before").GetProperty("onHand").GetInt32());
        Assert.Equal(3, audited.GetProperty("after").GetProperty("onHand").GetInt32());
        Assert.Equal(0, audited.GetProperty("after").GetProperty("available").GetInt32());

        var balance = await db.Inventory.AsNoTracking().SingleAsync(ct);
        Assert.Equal((3, 3), (balance.OnHand, balance.Reserved));
        var movements = await db.InventoryMovements.AsNoTracking().OrderBy(item => item.OnHandBefore).ToListAsync(ct);
        Assert.Collection(movements,
            gainMovement => Assert.Equal((8, 12, 3, 3, "COUNT_GAIN_2"),
                (gainMovement.OnHandBefore, gainMovement.OnHandAfter, gainMovement.ReservedBefore, gainMovement.ReservedAfter, gainMovement.Reason)),
            lossMovement => Assert.Equal((12, 3, 3, 3, "COUNT_LOSS"),
                (lossMovement.OnHandBefore, lossMovement.OnHandAfter, lossMovement.ReservedBefore, lossMovement.ReservedAfter, lossMovement.Reason)));
        Assert.Equal(2, await db.OutboxEvents.CountAsync(ct));
    });

    [Fact]
    public Task CorrectionRejectsInvalidDeltasReasonsAndUnauthorizedStores() => RunAsync(async (db, api, ct) =>
    {
        var fixture = await SeedInventoryAsync(db, ct);
        db.Inventory.Add(new InventoryBalance(fixture.Store.Id, fixture.Product.Id, CreatedAt, onHand: 10, reserved: 4));
        await db.SaveChangesAsync(ct);
        var managerToken = api.Token(fixture.Manager.IdentitySubject);
        var input = new CorrectionInput(fixture.Store.Id, fixture.Product.Id, "correction", -1, "CYCLE_COUNT");
        await ExpectAsync(HttpStatusCode.Unauthorized, null, input);
        await ExpectAsync(HttpStatusCode.Forbidden, managerToken, input with { StoreId = fixture.OtherStore.Id });
        await ExpectAsync(HttpStatusCode.Forbidden, api.Token(fixture.Viewer.IdentitySubject), input);
        await ExpectAsync(HttpStatusCode.Forbidden, api.Token(fixture.Associate.IdentitySubject), input);
        await ExpectAsync(HttpStatusCode.Forbidden, api.Token(fixture.Admin.IdentitySubject, mfa: true), input);
        await ExpectAsync(HttpStatusCode.NotFound, managerToken, input with { ProductId = Guid.NewGuid() });
        await ExpectAsync(HttpStatusCode.BadRequest, managerToken, input with { QuantityDelta = 0 }, field: "quantityDelta");
        foreach (var delta in new[] { -7, -11, int.MinValue })
        {
            await ExpectAsync(HttpStatusCode.Conflict, managerToken, input with { QuantityDelta = delta }, "insufficient-stock");
        }

        await ExpectAsync(HttpStatusCode.Conflict, managerToken, input with { QuantityDelta = int.MaxValue }, "inventory-balance-conflict");

        foreach (var code in new[] { null, "", "count", " COUNT", "7COUNT", "COUNT.GAIN", "CÖUNT", new string('A', 65) })
        {
            await ExpectAsync(HttpStatusCode.BadRequest, managerToken, input with { ReasonCode = code }, field: "reasonCode");
        }

        await ExpectAsync(HttpStatusCode.BadRequest, managerToken, new { input.StoreId, input.ProductId, input.Kind, input.QuantityDelta },
            field: "reasonCode");
        await ExpectAsync(HttpStatusCode.BadRequest, managerToken, new
        {
            input.StoreId,
            input.ProductId,
            input.Kind,
            input.QuantityDelta,
            Reason = "Cycle count"
        }, field: "reason");
        await ExpectAsync(HttpStatusCode.BadRequest, managerToken, new
        {
            input.StoreId,
            input.ProductId,
            input.Kind,
            QuantityDelta = -1.5,
            input.ReasonCode
        });
        fixture.Store.SetActive(false, CreatedAt.AddMinutes(1));
        await db.SaveChangesAsync(ct);
        await ExpectAsync(HttpStatusCode.Forbidden, managerToken, input);

        var balance = await db.Inventory.AsNoTracking().SingleAsync(ct);
        Assert.Equal((10, 4, CreatedAt), (balance.OnHand, balance.Reserved, balance.UpdatedAtUtc));
        Assert.False(await db.InventoryMovements.AnyAsync(ct));
        Assert.False(await db.OutboxEvents.AnyAsync(ct));

        async Task ExpectAsync(HttpStatusCode status, string? token, object body, string? code = null, string? field = null)
        {
            using var response = await api.SendAsync(HttpMethod.Post, AdjustmentsRoute, token, ct, body);
            await AssertContractProblemAsync(response, status, ct, code);
            if (field is not null)
            {
                using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                Assert.True(problem.RootElement.GetProperty("errors").TryGetProperty(field, out _));
            }
        }
    });

    [Fact]
    public Task ConcurrentDownwardCorrectionsUseTheLockedBalanceAndCannotConsumeReservedStock()
    {
        var writes = new InventoryWriteProbe(InventoryWriteProbe.LockBalance, expectedAttempts: 2);
        return RunAsync(async (db, api, ct) =>
        {
            var fixture = await SeedInventoryAsync(db, ct);
            db.Inventory.Add(new InventoryBalance(fixture.Store.Id, fixture.Product.Id, CreatedAt, onHand: 10, reserved: 4));
            await db.SaveChangesAsync(ct);
            var token = api.Token(fixture.Manager.IdentitySubject);
            var input = new CorrectionInput(fixture.Store.Id, fixture.Product.Id, "correction", -4, "COUNT_LOSS");

            var responses = await Task.WhenAll(api.SendAsync(HttpMethod.Post, AdjustmentsRoute, token, ct, input),
                api.SendAsync(HttpMethod.Post, AdjustmentsRoute, token, ct, input));
            using var first = responses[0];
            using var second = responses[1];
            Assert.Equal(2, writes.Attempts);
            Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Created);
            var rejected = Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Conflict);
            await AssertContractProblemAsync(rejected, HttpStatusCode.Conflict, ct, "insufficient-stock");
            var balance = await db.Inventory.AsNoTracking().SingleAsync(ct);
            Assert.Equal((6, 4), (balance.OnHand, balance.Reserved));
            var movement = await db.InventoryMovements.SingleAsync(ct);
            Assert.Equal((10, 6, 4, 4), (movement.OnHandBefore, movement.OnHandAfter, movement.ReservedBefore, movement.ReservedAfter));
            Assert.Equal(movement.EventId, (await db.OutboxEvents.SingleAsync(ct)).EventId);
        }, writes);
    }

    [Fact]
    public Task CorrectionRollsBackExistingBalanceAndAuditWhenCommitFails() => RunAsync(async (db, api, ct) =>
    {
        var fixture = await SeedInventoryAsync(db, ct);
        db.Inventory.Add(new InventoryBalance(fixture.Store.Id, fixture.Product.Id, CreatedAt, onHand: 8, reserved: 3));
        await db.SaveChangesAsync(ct);
        await RejectMovementCommitAsync(db, ct);
        var token = api.Token(fixture.Manager.IdentitySubject);
        var input = new CorrectionInput(fixture.Store.Id, fixture.Product.Id, "correction", -3, "COUNT_LOSS");

        using var rejected = await api.SendAsync(HttpMethod.Post, AdjustmentsRoute, token, ct, input);

        await AssertContractProblemAsync(rejected, HttpStatusCode.InternalServerError, ct, "internal-error");
        Assert.DoesNotContain("Injected movement failure", await rejected.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
        var balance = await db.Inventory.AsNoTracking().SingleAsync(ct);
        Assert.Equal((8, 3, CreatedAt), (balance.OnHand, balance.Reserved, balance.UpdatedAtUtc));
        Assert.False(await db.InventoryMovements.AnyAsync(ct));
        Assert.False(await db.OutboxEvents.AnyAsync(ct));

        await AllowMovementCommitAsync(db, ct);
        using var retry = await api.SendAsync(HttpMethod.Post, AdjustmentsRoute, token, ct, input);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        var current = await db.Inventory.AsNoTracking().SingleAsync(ct);
        Assert.Equal((5, 3), (current.OnHand, current.Reserved));
        var movement = await db.InventoryMovements.SingleAsync(ct);
        Assert.Equal((8, 5), (movement.OnHandBefore, movement.OnHandAfter));
        Assert.Equal(movement.EventId, (await db.OutboxEvents.SingleAsync(ct)).EventId);
    });

    private sealed record CorrectionInput(Guid StoreId, Guid ProductId, string Kind, int QuantityDelta, string? ReasonCode);
}
