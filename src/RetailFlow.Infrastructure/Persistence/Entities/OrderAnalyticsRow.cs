using RetailFlow.Domain.Orders;

namespace RetailFlow.Infrastructure.Persistence.Entities;

public sealed class OrderAnalyticsRow
{
    public Guid OrderId { get; init; }
    public Guid StoreId { get; init; }
    public OrderStatus Status { get; init; }
    public DateTime CreatedAtUtc { get; init; }
    public DateTime StateChangedAtUtc { get; init; }
    public decimal CompletedSalesAmount { get; init; }
    public Guid? LastEventId { get; init; }
}
