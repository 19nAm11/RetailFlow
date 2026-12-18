using RetailFlow.Application.Events;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Orders;
using RetailFlow.Infrastructure.Persistence;

namespace RetailFlow.Worker;

public sealed class OrderAnalyticsEventHandler(PostgresProcessedMessages receipts) : IEventDeliveryHandler
{
    public const string ConsumerName = "retailflow.analytics.orders";

    public async Task<AuditDeliveryOutcome> HandleAsync(AuditDelivery delivery, CancellationToken cancellationToken)
    {
        var message = DeliveredEventEnvelope.Read(delivery);
        if (message is null || ReadStatus(message) is not { } status)
        {
            return AuditDeliveryOutcome.Reject;
        }

        try
        {
            var result = await receipts.ExecuteAsync(ConsumerName, message, async (db, token) =>
            {
                if (!await PostgresOrderAnalytics.TryApplyAsync(db, message, status, token))
                {
                    throw new UnrecognizedOrderEventException();
                }
            }, cancellationToken);
            return result is ProcessedMessageOutcome.Committed or ProcessedMessageOutcome.Duplicate
                ? AuditDeliveryOutcome.Acknowledge
                : AuditDeliveryOutcome.Reject;
        }
        catch (UnrecognizedOrderEventException)
        {
            return AuditDeliveryOutcome.Reject;
        }
    }

    private static OrderStatus? ReadStatus(IntegrationEventEnvelope message) => (message.EventType, message.SchemaVersion) switch
    {
        (OrderReserved.EventType, OrderReserved.SchemaVersion) => OrderStatus.Reserved,
        (OrderConfirmed.EventType, OrderConfirmed.SchemaVersion) => OrderStatus.Confirmed,
        (OrderCancelled.EventType, OrderCancelled.SchemaVersion) => OrderStatus.Cancelled,
        (OrderExpired.EventType, OrderExpired.SchemaVersion) => OrderStatus.Expired,
        _ => null
    };

    private sealed class UnrecognizedOrderEventException : Exception;
}
