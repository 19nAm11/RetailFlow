namespace RetailFlow.Worker;

public sealed record AuditDelivery(string RoutingKey, string? MessageId, string? CorrelationId, string? ContentType,
    bool Redelivered, ReadOnlyMemory<byte> Body);

public enum AuditDeliveryOutcome
{
    Retry,
    Acknowledge,
    Reject
}

public interface IEventDeliveryHandler
{
    /// <summary>Handles one delivery. Return Acknowledge only after durable work commits, and honor cancellation.</summary>
    Task<AuditDeliveryOutcome> HandleAsync(AuditDelivery delivery, CancellationToken cancellationToken);
}

public interface IAuditEventHandler : IEventDeliveryHandler;
