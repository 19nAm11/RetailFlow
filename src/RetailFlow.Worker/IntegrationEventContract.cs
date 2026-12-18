using System.Text.Json;
using RetailFlow.Application.Events;
using RetailFlow.Application.Inventory;
using RetailFlow.Application.Orders;

namespace RetailFlow.Worker;

internal static class IntegrationEventContract
{
    public static bool HasValidPayload(IntegrationEventEnvelope message)
    {
        var payload = message.Payload;
        if (payload.ValueKind != JsonValueKind.Object || ReadId(payload, "storeId") is not { } storeId ||
            ReadId(payload, "correlationId") != message.CorrelationId)
        {
            return false;
        }

        var hasActor = ReadId(payload, "actorUserId").HasValue;
        if ((message.EventType, message.SchemaVersion) == (InventoryAdjusted.EventType, InventoryAdjusted.SchemaVersion))
        {
            return message.AggregateId == storeId && hasActor && ReadId(payload, "movementId").HasValue &&
                ReadId(payload, "productId").HasValue && HasValidAdjustment(payload);
        }

        if (ReadId(payload, "orderId") != message.AggregateId)
        {
            return false;
        }

        return (message.EventType, message.SchemaVersion) switch
        {
            (OrderReserved.EventType, OrderReserved.SchemaVersion) => hasActor && ReadUtc(payload, "expiresAt") > message.OccurredAt,
            (OrderConfirmed.EventType, OrderConfirmed.SchemaVersion) => hasActor && ReadUtc(payload, "confirmedAt") == message.OccurredAt,
            (OrderCancelled.EventType, OrderCancelled.SchemaVersion) => hasActor && ReadUtc(payload, "cancelledAt") == message.OccurredAt,
            (OrderExpired.EventType, OrderExpired.SchemaVersion) => !payload.TryGetProperty("actorUserId", out _) &&
                ReadUtc(payload, "expiredAt") == message.OccurredAt,
            _ => false
        };
    }

    public static Guid? ReadId(JsonElement payload, string name) => payload.TryGetProperty(name, out var property) &&
        property.ValueKind == JsonValueKind.String && property.TryGetGuid(out var id) && id != Guid.Empty ? id : null;

    private static DateTime? ReadUtc(JsonElement payload, string name) => payload.TryGetProperty(name, out var property) &&
        property.ValueKind == JsonValueKind.String && property.TryGetDateTime(out var instant) && instant.Kind == DateTimeKind.Utc ? instant : null;

    private static bool HasValidAdjustment(JsonElement payload) =>
        payload.TryGetProperty("quantityDelta", out var quantity) && quantity.ValueKind == JsonValueKind.Number &&
        quantity.TryGetInt32(out var delta) && payload.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String &&
        (kind.GetString() == "receipt" && delta > 0 || kind.GetString() == "correction" && delta != 0);
}
