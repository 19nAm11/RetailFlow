namespace RetailFlow.Infrastructure.Persistence.Entities;

public sealed class AccessAuditEntry
{
    public Guid Id { get; init; }
    public Guid ActorUserId { get; init; }
    public Guid TargetUserId { get; init; }
    public Guid? StoreId { get; init; }
    public required string Action { get; init; }
    public required string Outcome { get; init; }
    public required string Details { get; init; }
    public DateTime OccurredAt { get; init; }
}
