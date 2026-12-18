using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Domain.Inventory;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Fact]
    public Task ConcurrentPhysicalAdjustmentsReconcileCommittedResponsesHistoryAndBalance()
    {
        var writers = new InventoryWriteProbe(InventoryWriteProbe.LockBalance, expectedAttempts: 5);
        return RunAsync(async (db, api, ct) =>
        {
            var fixture = await SeedInventoryAsync(db, ct);
            const int startingOnHand = 10;
            const int startingReserved = 4;
            db.Inventory.Add(new InventoryBalance(fixture.Store.Id, fixture.Product.Id, CreatedAt, startingOnHand, startingReserved));
            await db.SaveChangesAsync(ct);
            await db.Database.ExecuteSqlRawAsync("""
                CREATE FUNCTION retailflow.test_reject_marked_movement() RETURNS trigger LANGUAGE plpgsql AS $failure$
                BEGIN
                    RAISE EXCEPTION 'Injected adjustment commit failure' USING ERRCODE = '23514';
                    RETURN NEW;
                END;
                $failure$;
                CREATE CONSTRAINT TRIGGER test_reject_marked_movement AFTER INSERT ON retailflow.inventory_movements
                    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
                    WHEN (NEW.reason = 'REJECT_TEST_COMMIT') EXECUTE FUNCTION retailflow.test_reject_marked_movement();
                """, ct);

            var token = api.Token(fixture.Manager.IdentitySubject);
            var adjustments = new[]
            {
                new AuditAdjustment(InventoryMovementKind.Receipt, 8, "Supplier shipment"),
                new AuditAdjustment(InventoryMovementKind.Correction, 4, "COUNT_GAIN"),
                new AuditAdjustment(InventoryMovementKind.Correction, -3, "COUNT_LOSS"),
                new AuditAdjustment(InventoryMovementKind.Correction, -100, "COUNT_LOSS", HttpStatusCode.Conflict, "insufficient-stock"),
                new AuditAdjustment(InventoryMovementKind.Correction, 7, "REJECT_TEST_COMMIT", HttpStatusCode.InternalServerError, "internal-error")
            };
            var results = await Task.WhenAll(adjustments.Select(SubmitAsync));
            Assert.Equal(adjustments.Length, writers.Attempts);
            Assert.Equal(adjustments.Length, results.Select(result => result.CorrelationId).Distinct().Count());

            var movements = await db.InventoryMovements.AsNoTracking().ToListAsync(ct);
            var events = await db.OutboxEvents.AsNoTracking().ToListAsync(ct);
            Assert.Equal(3, movements.Count);
            Assert.Equal(3, events.Count);
            foreach (var result in results.Where(result => result.MovementId.HasValue))
            {
                var movement = Assert.Single(movements, row => row.CorrelationId == result.CorrelationId);
                Assert.Equal(result.MovementId, movement.Id);
                Assert.Equal((fixture.Store.Id, fixture.Product.Id), (movement.StoreId, movement.ProductId));
                Assert.Equal(fixture.Manager.Id, movement.ActorUserId);
                Assert.Equal((result.Adjustment.Kind, result.Adjustment.Delta, result.Adjustment.Reason),
                    (movement.Kind, movement.OnHandDelta, movement.Reason));
                Assert.Equal(0, movement.ReservedDelta);

                var envelope = Assert.Single(events, row => row.EventId == movement.EventId);
                Assert.Equal("inventory.adjusted", envelope.EventType);
                Assert.Equal(1, envelope.SchemaVersion);
                Assert.Equal((fixture.Store.Id, fixture.Store.Id), (envelope.StoreId, envelope.AggregateId));
                Assert.Null(envelope.OrderId);
                Assert.Null(envelope.PublishedAtUtc);
                Assert.Equal(movement.OccurredAtUtc, envelope.CreatedAtUtc);
                Assert.Equal(DateTimeKind.Utc, envelope.CreatedAtUtc.Kind);
                Assert.Equal(envelope.CreatedAtUtc, envelope.DispatchAfterAtUtc);
                using var payload = JsonDocument.Parse(envelope.Payload);
                Assert.Equal(new[] { "actorUserId", "correlationId", "kind", "movementId", "productId", "quantityDelta", "storeId" },
                    JsonFields(payload.RootElement));
                Assert.Equal(movement.Id, payload.RootElement.GetProperty("movementId").GetGuid());
                Assert.Equal(fixture.Store.Id, payload.RootElement.GetProperty("storeId").GetGuid());
                Assert.Equal(fixture.Product.Id, payload.RootElement.GetProperty("productId").GetGuid());
                Assert.Equal(fixture.Manager.Id, payload.RootElement.GetProperty("actorUserId").GetGuid());
                Assert.Equal(movement.Kind == InventoryMovementKind.Receipt ? "receipt" : "correction",
                    payload.RootElement.GetProperty("kind").GetString());
                Assert.Equal(movement.CorrelationId, payload.RootElement.GetProperty("correlationId").GetGuid());
                Assert.Equal(movement.OnHandDelta, payload.RootElement.GetProperty("quantityDelta").GetInt32());
            }

            foreach (var result in results.Where(result => !result.MovementId.HasValue))
            {
                Assert.DoesNotContain(movements, row => row.CorrelationId == result.CorrelationId);
            }

            // Follow the recorded snapshots independently of timestamp ties or request completion order.
            var byBefore = movements.ToDictionary(row => (row.OnHandBefore, row.ReservedBefore));
            var current = (OnHand: startingOnHand, Reserved: startingReserved);
            for (var step = 0; step < movements.Count; step++)
            {
                Assert.True(byBefore.Remove(current, out var next), $"The audit chain breaks at {current}.");
                current = (next.OnHandAfter, next.ReservedAfter);
            }

            var balance = await db.Inventory.AsNoTracking().SingleAsync(ct);
            Assert.Equal((19, 4), current);
            Assert.Equal(current, (balance.OnHand, balance.Reserved));
            Assert.Equal(current.OnHand - current.Reserved, balance.Available);
            Assert.Equal(current.OnHand - startingOnHand, movements.Sum(row => row.OnHandDelta));

            var historyPath = $"{MovementHistoryRoute}?storeId={fixture.Store.Id}&productId={fixture.Product.Id}&limit=2";
            var first = await ReadMovementPageAsync(api, historyPath, token, ct);
            var last = await ReadMovementPageAsync(api, MovementNextPage(historyPath, first.Cursor), token, ct);
            Assert.Equal(2, first.Items.Length);
            Assert.Single(last.Items);
            Assert.Null(last.Cursor);
            var listed = first.Items.Concat(last.Items).ToArray();
            Assert.Equal(movements.Select(row => row.Id).Order(), MovementIds(listed).Order());
            foreach (var entry in listed)
            {
                var movement = Assert.Single(movements, row => row.Id == entry.GetProperty("id").GetGuid());
                Assert.Equal(movement.CorrelationId, entry.GetProperty("correlationId").GetGuid());
                Assert.Equal((movement.OnHandBefore, movement.ReservedBefore, movement.OnHandBefore - movement.ReservedBefore),
                    InventoryQuantities(entry.GetProperty("before")));
                Assert.Equal((movement.OnHandAfter, movement.ReservedAfter, movement.OnHandAfter - movement.ReservedAfter),
                    InventoryQuantities(entry.GetProperty("after")));
            }

            using var stock = await api.SendAsync(HttpMethod.Get, InventoryDetailPath(fixture.Store.Id, fixture.Product.Id), token, ct);
            Assert.Equal(HttpStatusCode.OK, stock.StatusCode);
            using var body = JsonDocument.Parse(await stock.Content.ReadAsStringAsync(ct));
            Assert.Equal((balance.OnHand, balance.Reserved, balance.Available), InventoryQuantities(body.RootElement));

            async Task<(AuditAdjustment Adjustment, Guid CorrelationId, Guid? MovementId)> SubmitAsync(AuditAdjustment adjustment)
            {
                object input = adjustment.Kind == InventoryMovementKind.Receipt
                    ? fixture.Input with { QuantityDelta = adjustment.Delta, Reason = adjustment.Reason }
                    : new CorrectionInput(fixture.Store.Id, fixture.Product.Id, "correction", adjustment.Delta, adjustment.Reason);
                using var response = await api.SendAsync(HttpMethod.Post, AdjustmentsRoute, token, ct, input);
                var correlationId = Guid.Parse(Assert.Single(response.Headers.GetValues("X-Correlation-ID")));
                if (adjustment.ExpectedStatus != HttpStatusCode.Created)
                {
                    await AssertContractProblemAsync(response, adjustment.ExpectedStatus, ct, adjustment.ProblemCode);
                    return (adjustment, correlationId, null);
                }

                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
                using var created = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                var movementId = created.RootElement.GetProperty("id").GetGuid();
                Assert.Equal(correlationId, created.RootElement.GetProperty("correlationId").GetGuid());
                Assert.Equal(adjustment.Delta, created.RootElement.GetProperty("onHandDelta").GetInt32());
                return (adjustment, correlationId, movementId);
            }
        }, writers);
    }

    private sealed record AuditAdjustment(InventoryMovementKind Kind, int Delta, string Reason,
        HttpStatusCode ExpectedStatus = HttpStatusCode.Created, string? ProblemCode = null);
}
