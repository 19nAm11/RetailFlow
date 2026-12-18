using System.Text.Json;
using RetailFlow.Application.Events;

namespace RetailFlow.Worker;

internal static class DeliveredEventEnvelope
{
    public static IntegrationEventEnvelope? Read(AuditDelivery delivery)
    {
        IntegrationEventEnvelope? message;
        try
        {
            using var document = JsonDocument.Parse(delivery.Body, new JsonDocumentOptions { AllowDuplicateProperties = false });
            message = document.RootElement.Deserialize(IntegrationEventJsonContext.Default.IntegrationEventEnvelope);
        }
        catch (JsonException)
        {
            return null;
        }

        if (message is null || message.EventId == Guid.Empty || message.AggregateId == Guid.Empty ||
            message.CorrelationId == Guid.Empty || message.OccurredAt.Kind != DateTimeKind.Utc ||
            message.EventType != delivery.RoutingKey ||
            (delivery.MessageId is not null && (!Guid.TryParse(delivery.MessageId, out var id) || id != message.EventId)) ||
            (delivery.CorrelationId is not null && (!Guid.TryParse(delivery.CorrelationId, out var correlation) || correlation != message.CorrelationId)) ||
            !IntegrationEventContract.HasValidPayload(message))
        {
            return null;
        }

        return message;
    }
}
