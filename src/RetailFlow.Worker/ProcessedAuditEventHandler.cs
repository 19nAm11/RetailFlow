using RetailFlow.Infrastructure.Persistence;

namespace RetailFlow.Worker;

public sealed class ProcessedAuditEventHandler(PostgresProcessedMessages receipts) : IAuditEventHandler
{
    public const string ConsumerName = "retailflow.audit";

    public async Task<AuditDeliveryOutcome> HandleAsync(AuditDelivery delivery, CancellationToken cancellationToken)
    {
        var message = DeliveredEventEnvelope.Read(delivery);
        if (message is null)
        {
            return AuditDeliveryOutcome.Reject;
        }

        var result = await receipts.ExecuteAsync(ConsumerName, message, cancellationToken: cancellationToken);
        return result is ProcessedMessageOutcome.Committed or ProcessedMessageOutcome.Duplicate
            ? AuditDeliveryOutcome.Acknowledge
            : AuditDeliveryOutcome.Reject;
    }
}
