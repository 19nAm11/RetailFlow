namespace RetailFlow.Infrastructure.Persistence.Entities;

public sealed class AnalyticsRebuildRun
{
    public Guid RunId { get; init; }
    public DateTime SnapshotAtUtc { get; init; }
    public DateTime CompletedAtUtc { get; init; }
    public required string OperatorName { get; init; }
    public required string Ticket { get; init; }
    public required string Report { get; init; }
}
