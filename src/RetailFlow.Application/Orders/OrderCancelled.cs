using System.Text.Json.Serialization;

namespace RetailFlow.Application.Orders;

public sealed record OrderCancelled(
    [property: JsonPropertyName("orderId")] Guid OrderId,
    [property: JsonPropertyName("storeId")] Guid StoreId,
    [property: JsonPropertyName("actorUserId")] Guid ActorUserId,
    [property: JsonPropertyName("correlationId")] Guid CorrelationId,
    [property: JsonPropertyName("cancelledAt")] DateTime CancelledAt)
{
    public const string EventType = "order.cancelled";
    public const int SchemaVersion = 1;
}
