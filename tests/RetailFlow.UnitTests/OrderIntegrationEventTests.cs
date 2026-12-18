using System.Text.Json;
using RetailFlow.Application.Orders;
using Xunit;

namespace RetailFlow.UnitTests;

public sealed class OrderIntegrationEventTests
{
    private static readonly Guid EventId = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid OrderId = Guid.Parse("20000000-0000-0000-0000-000000000002");
    private static readonly Guid StoreId = Guid.Parse("30000000-0000-0000-0000-000000000003");
    private static readonly Guid ActorId = Guid.Parse("40000000-0000-0000-0000-000000000004");
    private static readonly Guid CorrelationId = Guid.Parse("50000000-0000-0000-0000-000000000005");
    private static readonly DateTime OccurredAt = new DateTime(2026, 12, 13, 14, 5, 10, DateTimeKind.Utc).AddMicroseconds(123456);

    [Theory]
    [InlineData("order.reserved", "expiresAt", "2026-12-13T14:20:10.123456Z", true)]
    [InlineData("order.confirmed", "confirmedAt", "2026-12-13T14:05:10.123456Z", true)]
    [InlineData("order.cancelled", "cancelledAt", "2026-12-13T14:05:10.123456Z", true)]
    [InlineData("order.expired", "expiredAt", "2026-12-13T14:05:10.123456Z", false)]
    public void VersionOneWireContractHasOnlyTheDocumentedFields(string eventType, string timestampField, string timestamp, bool hasActor)
    {
        var message = eventType switch
        {
            "order.reserved" => OrderIntegrationEvent.Create(EventId, OccurredAt,
                new OrderReserved(OrderId, StoreId, ActorId, CorrelationId, OccurredAt.AddMinutes(15))),
            "order.confirmed" => OrderIntegrationEvent.Create(EventId,
                new OrderConfirmed(OrderId, StoreId, ActorId, CorrelationId, OccurredAt)),
            "order.cancelled" => OrderIntegrationEvent.Create(EventId,
                new OrderCancelled(OrderId, StoreId, ActorId, CorrelationId, OccurredAt)),
            "order.expired" => OrderIntegrationEvent.Create(EventId, new OrderExpired(OrderId, StoreId, CorrelationId, OccurredAt)),
            _ => throw new ArgumentOutOfRangeException(nameof(eventType))
        };
        var actorField = hasActor ? $"\"actorUserId\": \"{ActorId:D}\"," : string.Empty;
        using var expected = JsonDocument.Parse($$"""
            {
              "eventId": "{{EventId:D}}",
              "eventType": "{{eventType}}",
              "schemaVersion": 1,
              "aggregateId": "{{OrderId:D}}",
              "occurredAt": "2026-12-13T14:05:10.123456Z",
              "correlationId": "{{CorrelationId:D}}",
              "payload": {
                "orderId": "{{OrderId:D}}",
                "storeId": "{{StoreId:D}}",
                {{actorField}}
                "correlationId": "{{CorrelationId:D}}",
                "{{timestampField}}": "{{timestamp}}"
              }
            }
            """);

        var serialized = JsonSerializer.SerializeToElement(message);
        Assert.True(JsonElement.DeepEquals(expected.RootElement, serialized), serialized.GetRawText());
        var read = Assert.IsType<OrderIntegrationEvent>(serialized.Deserialize<OrderIntegrationEvent>());
        Assert.Equal((EventId, eventType, 1, OrderId, OccurredAt, CorrelationId),
            (read.EventId, read.EventType, read.SchemaVersion, read.AggregateId, read.OccurredAt, read.CorrelationId));
        Assert.Equal(DateTimeKind.Utc, read.OccurredAt.Kind);
        Assert.True(JsonElement.DeepEquals(message.Payload, read.Payload));
    }

    [Fact]
    public void NewEventsRequireUtcAndNonemptyEnvelopeIdentifiers()
    {
        var expired = new OrderExpired(OrderId, StoreId, CorrelationId, OccurredAt);
        Assert.Throws<ArgumentOutOfRangeException>(() => OrderIntegrationEvent.Create(Guid.Empty, expired));
        Assert.Throws<ArgumentOutOfRangeException>(() => OrderIntegrationEvent.Create(EventId, expired with { OrderId = Guid.Empty }));
        Assert.Throws<ArgumentOutOfRangeException>(() => OrderIntegrationEvent.Create(EventId, expired with { CorrelationId = Guid.Empty }));
        Assert.Throws<ArgumentException>(() => OrderIntegrationEvent.Create(EventId, expired with
        {
            ExpiredAt = DateTime.SpecifyKind(OccurredAt, DateTimeKind.Unspecified)
        }));
        Assert.Throws<ArgumentException>(() => OrderIntegrationEvent.Create(EventId, OccurredAt,
            new OrderReserved(OrderId, StoreId, ActorId, CorrelationId, OccurredAt)));
    }
}
