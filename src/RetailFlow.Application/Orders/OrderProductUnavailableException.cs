namespace RetailFlow.Application.Orders;

public sealed class OrderProductUnavailableException(Guid productId)
    : InvalidOperationException("A requested product is unavailable for new orders.")
{
    public Guid ProductId { get; } = productId;
}
