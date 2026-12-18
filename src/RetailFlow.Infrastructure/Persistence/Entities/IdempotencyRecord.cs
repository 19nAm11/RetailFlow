namespace RetailFlow.Infrastructure.Persistence.Entities;

public sealed class IdempotencyRecord
{
    public Guid ActorUserId { get; private set; }
    public Guid StoreId { get; private set; }
    public string Operation { get; private set; } = null!;
    public string IdempotencyKey { get; private set; } = null!;
    public bool IsLegacyStoreBinding { get; private set; }
    public byte[] RequestHash { get; private set; } = null!;
    public string Status { get; private set; } = null!;
    public int? ResponseStatus { get; private set; }
    public string? ResponseBody { get; private set; }
    public Guid? OrderId { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime? CompletedAtUtc { get; private set; }
}
