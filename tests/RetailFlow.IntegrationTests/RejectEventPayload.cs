using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using RetailFlow.Application.Events;

namespace RetailFlow.IntegrationTests;

internal sealed class RejectEventPayload<T>(JsonTypeInfo<T> contract, Func<T, bool> shouldReject) : JsonConverter<T>
{
    public const string Error = "Injected event serialization failure";

    public IntegrationEventJsonContext CreateContext()
    {
        var options = new JsonSerializerOptions();
        options.Converters.Add(this);
        return new IntegrationEventJsonContext(options);
    }

    public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        JsonSerializer.Deserialize(ref reader, contract);

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
    {
        if (shouldReject(value))
        {
            // A writer can fail after it has already started producing JSON.
            writer.WriteStartObject();
            throw new JsonException(Error);
        }

        JsonSerializer.Serialize(writer, value, contract);
    }
}
