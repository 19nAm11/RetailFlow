using RetailFlow.Domain.Orders;

namespace RetailFlow.Application.Orders;

public sealed record OrderListOptions(Guid? StoreId, OrderStatus? Status, DateTime? CreatedFrom, DateTime? CreatedBefore,
    bool Descending, int Limit);

public sealed record OrderListPosition(DateTime CreatedAt, Guid Id);

public sealed record OrderSummary(Guid Id, Guid StoreId, OrderStatus Status, DateTime CreatedAt, DateTime ExpiresAt,
    DateTime? ClosedAt, decimal TotalAmount, string Currency);
