using RetailFlow.Domain.Orders;

namespace RetailFlow.Application.Orders;

public sealed record OrderDetails(Guid Id, Guid StoreId, OrderStatus Status, decimal TotalAmount, string Currency,
    DateTime CreatedAt, DateTime ExpiresAt, DateTime? ClosedAt, OrderLineDetails[] Items);

public sealed record OrderLineDetails(Guid ProductId, string Sku, int Quantity, decimal UnitPrice, decimal LineTotal);
