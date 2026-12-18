using System.Text.Json.Serialization;

namespace RetailFlow.Application.Inventory;

public sealed record InventoryAdjusted(
    [property: JsonPropertyName("movementId")] Guid MovementId,
    [property: JsonPropertyName("storeId")] Guid StoreId,
    [property: JsonPropertyName("productId")] Guid ProductId,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("quantityDelta")] int QuantityDelta,
    [property: JsonPropertyName("actorUserId")] Guid ActorUserId,
    [property: JsonPropertyName("correlationId")] Guid CorrelationId)
{
    public const string EventType = "inventory.adjusted";
    public const int SchemaVersion = 1;
}
