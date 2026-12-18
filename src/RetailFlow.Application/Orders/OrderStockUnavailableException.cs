namespace RetailFlow.Application.Orders;

public sealed class OrderStockUnavailableException(Guid productId)
    : InvalidOperationException("A requested product has insufficient available stock at this store.")
{
    public Guid ProductId { get; } = productId;
}
