using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RetailFlow.Application.Events;
using RetailFlow.Application.Inventory;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Orders;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Theory]
    [InlineData(OrderStatus.Reserved, "order.reserved", "expiresAt")]
    [InlineData(OrderStatus.Confirmed, "order.confirmed", "confirmedAt")]
    [InlineData(OrderStatus.Cancelled, "order.cancelled", "cancelledAt")]
    public Task OrderSerializationFailureRollsBackTheBusinessTransaction(OrderStatus transition, string eventType, string timestampField)
    {
        var failNext = 0;
        var rejectedWrites = 0;
        var json = IntegrationEventJsonContext.Default;
        var failingJson = transition switch
        {
            OrderStatus.Reserved => new RejectEventPayload<OrderReserved>(json.OrderReserved, _ => Reject()).CreateContext(),
            OrderStatus.Confirmed => new RejectEventPayload<OrderConfirmed>(json.OrderConfirmed, _ => Reject()).CreateContext(),
            OrderStatus.Cancelled => new RejectEventPayload<OrderCancelled>(json.OrderCancelled, _ => Reject()).CreateContext(),
            _ => throw new ArgumentOutOfRangeException(nameof(transition))
        };

        return RunAsync(async (db, api, ct) =>
        {
            const string key = "outbox-serialization";
            var (storeId, subject) = await SeedOrderCreationAsync(db, ct);
            var token = api.Token(subject);
            Guid orderId = default;
            if (transition != OrderStatus.Reserved)
            {
                using var original = await SubmitOrderAsync(api, storeId, token, ct, key);
                Assert.Equal(HttpStatusCode.Created, original.StatusCode);
                orderId = await ReadOrderIdAsync(original, ct);
            }

            var baseline = await CaptureOrderWriteStateAsync(db, ct);
            Volatile.Write(ref failNext, 1);
            using var failed = await SubmitAsync();
            await AssertOrderProblemAsync(failed, HttpStatusCode.InternalServerError, "internal-error", ct);
            Assert.DoesNotContain(RejectEventPayload<OrderReserved>.Error, await failed.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
            Assert.Equal(1, Volatile.Read(ref rejectedWrites));
            Assert.Equal(baseline, await CaptureOrderWriteStateAsync(db, ct));

            using var retried = await SubmitAsync();
            Assert.Equal(transition == OrderStatus.Reserved ? HttpStatusCode.Created : HttpStatusCode.OK, retried.StatusCode);
            orderId = await ReadOrderIdAsync(retried, ct);
            var order = await db.Orders.AsNoTracking().SingleAsync(ct);
            var message = await db.OutboxEvents.AsNoTracking().SingleAsync(row => row.EventType == eventType, ct);
            Assert.Equal((orderId, transition), (order.Id, order.Status));
            Assert.Equal(orderId, message.AggregateId);
            Assert.Equal(1, message.SchemaVersion);
            Assert.Equal(order.UpdatedAtUtc, message.CreatedAtUtc);
            Assert.Equal(DateTimeKind.Utc, message.CreatedAtUtc.Kind);
            Assert.Equal(message.CreatedAtUtc, message.DispatchAfterAtUtc);
            Assert.Null(message.PublishedAtUtc);
            Assert.Equal(0, message.AttemptCount);
            using var payload = JsonDocument.Parse(message.Payload);
            var correlationId = ReadCorrelation(retried);
            Assert.Equal(correlationId, payload.RootElement.GetProperty("correlationId").GetGuid());
            Assert.NotEqual(correlationId, ReadCorrelation(failed));
            Assert.Equal(transition == OrderStatus.Reserved ? order.ExpiresAtUtc : order.ClosedAtUtc!.Value,
                payload.RootElement.GetProperty(timestampField).GetDateTime());
            Assert.Equal(transition == OrderStatus.Reserved ? 1 : 2, await db.OutboxEvents.CountAsync(ct));
            Assert.Equal(1, await db.IdempotencyRecords.CountAsync(ct));

            Task<HttpResponseMessage> SubmitAsync() => transition switch
            {
                OrderStatus.Reserved => SubmitOrderAsync(api, storeId, token, ct, key),
                OrderStatus.Confirmed => api.SendAsync(HttpMethod.Post, ConfirmRoute(orderId), token, ct),
                _ => api.SendAsync(HttpMethod.Post, CancelRoute(orderId), token, ct)
            };
        }, configureServices: services => services.AddSingleton(failingJson));

        bool Reject()
        {
            if (Interlocked.Exchange(ref failNext, 0) == 0)
            {
                return false;
            }

            Interlocked.Increment(ref rejectedWrites);
            return true;
        }
    }

    [Fact]
    public Task ReceiptSerializationFailureRollsBackFirstInventoryRowAndAudit()
    {
        var failNext = 1;
        var json = new RejectEventPayload<InventoryAdjusted>(IntegrationEventJsonContext.Default.InventoryAdjusted,
            _ => Interlocked.Exchange(ref failNext, 0) == 1).CreateContext();

        return RunAsync(async (db, api, ct) =>
        {
            var fixture = await SeedInventoryAsync(db, ct);
            var token = api.Token(fixture.Manager.IdentitySubject);
            var baseline = await CaptureOrderWriteStateAsync(db, ct);
            using var failed = await api.SendAsync(HttpMethod.Post, AdjustmentsRoute, token, ct, fixture.Input);
            await AssertContractProblemAsync(failed, HttpStatusCode.InternalServerError, ct, "internal-error");
            Assert.DoesNotContain(RejectEventPayload<InventoryAdjusted>.Error, await failed.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
            Assert.Equal(0, Volatile.Read(ref failNext));
            Assert.Equal(baseline, await CaptureOrderWriteStateAsync(db, ct));
            Assert.Empty(await db.Inventory.ToListAsync(ct));

            using var retried = await api.SendAsync(HttpMethod.Post, AdjustmentsRoute, token, ct, fixture.Input);
            Assert.Equal(HttpStatusCode.Created, retried.StatusCode);
            Assert.Equal(fixture.Input.QuantityDelta, await db.Inventory.Select(row => row.OnHand).SingleAsync(ct));
            var movement = await db.InventoryMovements.SingleAsync(ct);
            var message = await db.OutboxEvents.SingleAsync(ct);
            Assert.Equal(movement.EventId, message.EventId);
            Assert.Equal(ReadCorrelation(retried), movement.CorrelationId);
        }, configureServices: services => services.AddSingleton(json));
    }
}
