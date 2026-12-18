using RetailFlow.Domain.Stores;

namespace RetailFlow.Infrastructure.Persistence.Entities;

public sealed class StoreMembership
{
    public Guid UserId { get; init; }
    public Guid StoreId { get; init; }
    public required string Role { get; set; }
    public DateTime GrantedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    public UserAccount User { get; private set; } = null!;
    public Store Store { get; private set; } = null!;
}
