using RetailFlow.Domain.Catalog;

namespace RetailFlow.Domain.Orders;

public sealed class OrderItem
{
    private OrderItem()
    {
    }

    public OrderItem(Guid productId, int quantity, decimal unitPrice)
    {
        if (productId == Guid.Empty)
        {
            throw new ArgumentException("Product ID is required.", nameof(productId));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quantity);
        Product.ValidateUnitPrice(unitPrice);

        // Validation already rejects fractional cents. This only removes extra trailing zeros.
        var snapshot = decimal.Round(unitPrice, Product.UnitPriceScale);
        var lineTotal = snapshot * quantity;
        if (lineTotal > Order.MaxTotalAmount)
        {
            throw new ArgumentOutOfRangeException(nameof(quantity), "Order line total exceeds the supported amount.");
        }

        ProductId = productId;
        Quantity = quantity;
        UnitPrice = snapshot;
    }

    public Guid ProductId { get; private set; }
    public int Quantity { get; private set; }
    public decimal UnitPrice { get; private set; }
    public decimal LineTotal => UnitPrice * Quantity;
}
