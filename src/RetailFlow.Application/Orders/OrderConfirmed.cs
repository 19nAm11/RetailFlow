using System.Text.Json.Serialization;

namespace RetailFlow.Application.Orders;

public sealed record OrderConfirmed(
    [property: JsonPropertyName("orderId")] Guid OrderId,
    [property: JsonPropertyName("storeId")] Guid StoreId,
    [property: JsonPropertyName("actorUserId")] Guid ActorUserId,
    [property: JsonPropertyName("correlationId")] Guid CorrelationId,
    [property: JsonPropertyName("confirmedAt")] DateTime ConfirmedAt)
{
    public const string EventType = "order.confirmed";
    public const int SchemaVersion = 1;
}
