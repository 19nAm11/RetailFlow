using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;

namespace RetailFlow.Tests.Shared;

// Only immutable values are shared. Every builder returns a new domain instance.
internal static class RetailFixture
{
    public static readonly DateTime CreatedAt = new(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
    public static readonly DateTime ExpiresAt = CreatedAt.AddMinutes(15);
    public static readonly Guid StoreId = new("10000000-0000-0000-0000-000000000001");
    public static readonly Guid OtherStoreId = new("10000000-0000-0000-0000-000000000002");
    public static readonly Guid CreatorId = new("20000000-0000-0000-0000-000000000001");
    public static readonly Guid ClosingUserId = new("20000000-0000-0000-0000-000000000002");
    public static readonly Guid OrderId = new("30000000-0000-0000-0000-000000000001");
    public static readonly Guid CorrelationId = new("40000000-0000-0000-0000-000000000001");
    public static readonly Guid ReserveMovementId = new("50000000-0000-0000-0000-000000000001");
    public static readonly Guid ClosingMovementId = new("50000000-0000-0000-0000-000000000002");
    public static readonly Guid ReserveEventId = new("60000000-0000-0000-0000-000000000001");
    public static readonly Guid ClosingEventId = new("60000000-0000-0000-0000-000000000002");
    public static readonly Guid ClosingCorrelationId = new("40000000-0000-0000-0000-000000000002");

    public static Guid ProductId(int number) => new(number, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1);

    public static Order BuildOrder(IEnumerable<OrderItem>? items = null, DateTime? expiresAt = null) =>
        new(OrderId, StoreId, CreatorId, CreatedAt, expiresAt ?? ExpiresAt,
            items ?? [new OrderItem(ProductId(1), 1, 10m)]);

    public static InventoryBalance BuildBalance(int onHand, int reserved = 0, int productNumber = 1,
        DateTime? updatedAt = null) =>
        new(StoreId, ProductId(productNumber), updatedAt ?? CreatedAt, onHand, reserved);
}
