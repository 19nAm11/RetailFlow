using System.Text.Json.Serialization;

namespace RetailFlow.Application.Orders;

public sealed record OrderExpired(
    [property: JsonPropertyName("orderId")] Guid OrderId,
    [property: JsonPropertyName("storeId")] Guid StoreId,
    [property: JsonPropertyName("correlationId")] Guid CorrelationId,
    [property: JsonPropertyName("expiredAt")] DateTime ExpiredAt)
{
    public const string EventType = "order.expired";
    public const int SchemaVersion = 1;
}
