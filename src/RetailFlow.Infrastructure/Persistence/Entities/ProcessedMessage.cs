namespace RetailFlow.Infrastructure.Persistence.Entities;

public sealed class ProcessedMessage
{
    public required string ConsumerName { get; init; }
    public Guid EventId { get; init; }
    public required string EventType { get; init; }
    public int SchemaVersion { get; init; }
    public DateTime ProcessedAtUtc { get; init; }
    public required string ResultCode { get; init; }
}
