using System.Text.Json.Serialization;

namespace RetailFlow.Application.Orders;

public sealed record OrderReserved(
    [property: JsonPropertyName("orderId")] Guid OrderId,
    [property: JsonPropertyName("storeId")] Guid StoreId,
    [property: JsonPropertyName("actorUserId")] Guid ActorUserId,
    [property: JsonPropertyName("correlationId")] Guid CorrelationId,
    [property: JsonPropertyName("expiresAt")] DateTime ExpiresAt)
{
    public const string EventType = "order.reserved";
    public const int SchemaVersion = 1;
}
