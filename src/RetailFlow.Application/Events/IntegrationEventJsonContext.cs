using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using RetailFlow.Application.Inventory;
using RetailFlow.Application.Orders;

namespace RetailFlow.Application.Events;

[JsonSerializable(typeof(OrderReserved))]
[JsonSerializable(typeof(OrderConfirmed))]
[JsonSerializable(typeof(OrderCancelled))]
[JsonSerializable(typeof(OrderExpired))]
[JsonSerializable(typeof(InventoryAdjusted))]
[JsonSerializable(typeof(IntegrationEventEnvelope))]
public sealed partial class IntegrationEventJsonContext : JsonSerializerContext
{
    public static JsonElement SerializePayload<T>(T payload, JsonTypeInfo<T> typeInfo)
    {
        JsonElement json;
        try
        {
            json = JsonSerializer.SerializeToElement(payload, typeInfo);
        }
        catch (Exception error) when (error is JsonException or NotSupportedException)
        {
            throw new IntegrationEventSerializationException(error);
        }

        return json.ValueKind == JsonValueKind.Object ? json : throw new IntegrationEventSerializationException();
    }
}

public sealed class IntegrationEventSerializationException(Exception? innerException = null)
    : Exception("The integration event payload could not be serialized as a JSON object.", innerException);
