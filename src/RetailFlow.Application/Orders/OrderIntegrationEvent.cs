using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using RetailFlow.Application.Events;

namespace RetailFlow.Application.Orders;

/// <summary>The transport contract for a committed order transition.</summary>
public sealed record OrderIntegrationEvent(
    Guid EventId, string EventType, int SchemaVersion, Guid AggregateId, DateTime OccurredAt, Guid CorrelationId, JsonElement Payload)
    : IntegrationEventEnvelope(EventId, EventType, SchemaVersion, AggregateId, OccurredAt, CorrelationId, Payload)
{
    public static OrderIntegrationEvent Create(Guid eventId, DateTime occurredAt, OrderReserved payload, IntegrationEventJsonContext? json = null)
    {
        if (payload.ExpiresAt.Kind != DateTimeKind.Utc || payload.ExpiresAt <= occurredAt)
        {
            throw new ArgumentException("The UTC reservation deadline must follow the event occurrence.", nameof(payload));
        }

        return Create(eventId, OrderReserved.EventType, OrderReserved.SchemaVersion, payload.OrderId, occurredAt, payload.CorrelationId,
            payload, (json ?? IntegrationEventJsonContext.Default).OrderReserved);
    }

    public static OrderIntegrationEvent Create(Guid eventId, OrderConfirmed payload, IntegrationEventJsonContext? json = null) =>
        Create(eventId, OrderConfirmed.EventType, OrderConfirmed.SchemaVersion, payload.OrderId, payload.ConfirmedAt, payload.CorrelationId,
            payload, (json ?? IntegrationEventJsonContext.Default).OrderConfirmed);

    public static OrderIntegrationEvent Create(Guid eventId, OrderCancelled payload, IntegrationEventJsonContext? json = null) =>
        Create(eventId, OrderCancelled.EventType, OrderCancelled.SchemaVersion, payload.OrderId, payload.CancelledAt, payload.CorrelationId,
            payload, (json ?? IntegrationEventJsonContext.Default).OrderCancelled);

    public static OrderIntegrationEvent Create(Guid eventId, OrderExpired payload, IntegrationEventJsonContext? json = null) =>
        Create(eventId, OrderExpired.EventType, OrderExpired.SchemaVersion, payload.OrderId, payload.ExpiredAt, payload.CorrelationId,
            payload, (json ?? IntegrationEventJsonContext.Default).OrderExpired);

    private static OrderIntegrationEvent Create<T>(Guid eventId, string eventType, int schemaVersion, Guid orderId,
        DateTime occurredAt, Guid correlationId, T payload, JsonTypeInfo<T> typeInfo)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(eventId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(orderId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(correlationId, Guid.Empty);
        if (occurredAt.Kind != DateTimeKind.Utc)
        {
            throw new ArgumentException("Event occurrence must be in UTC.", nameof(occurredAt));
        }

        return new OrderIntegrationEvent(eventId, eventType, schemaVersion, orderId, occurredAt, correlationId,
            IntegrationEventJsonContext.SerializePayload(payload, typeInfo));
    }
}
