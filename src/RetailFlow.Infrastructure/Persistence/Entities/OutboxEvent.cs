namespace RetailFlow.Infrastructure.Persistence.Entities;

public sealed class OutboxEvent
{
    public Guid EventId { get; init; }
    public Guid AggregateId { get; init; }
    public Guid StoreId { get; init; }
    public Guid? OrderId { get; init; }
    public required string EventType { get; init; }
    public int SchemaVersion { get; init; }
    public string? TraceParent { get; init; }
    public required string Payload { get; init; }
    public DateTime CreatedAtUtc { get; init; }
    public DateTime DispatchAfterAtUtc { get; set; }
    public int AttemptCount { get; set; }
    public Guid? ClaimToken { get; set; }
    public DateTime? ClaimedAtUtc { get; set; }
    public DateTime? PublishedAtUtc { get; set; }
    public DateTime? QuarantinedAtUtc { get; set; }
    public string? LastErrorCode { get; set; }
}
