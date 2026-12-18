using RetailFlow.Domain.Inventory;

namespace RetailFlow.Domain.Orders;

public enum StockReservationState
{
    Active,
    Consumed,
    Released
}

public sealed class StockReservation
{
    private StockReservation()
    {
    }

    public StockReservation(Order order, InventoryBalance inventory)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(inventory);
        if (order.Status != OrderStatus.Reserved)
        {
            throw new InvalidOperationException("Only orders in the reserved state can hold a new reservation.");
        }

        if (inventory.StoreId != order.StoreId)
        {
            throw new ArgumentException("Inventory must belong to the order's store.", nameof(inventory));
        }

        Item = order.Items.SingleOrDefault(item => item.ProductId == inventory.ProductId)
            ?? throw new ArgumentException("Inventory must match a product on the order.", nameof(inventory));
        Order = order;
        OrderId = order.Id;
        StoreId = order.StoreId;
        ProductId = inventory.ProductId;
    }

    public Guid OrderId { get; private set; }
    public Guid StoreId { get; private set; }
    public Guid ProductId { get; private set; }
    public Order Order { get; private set; } = null!;
    public OrderItem Item { get; private set; } = null!;
    public int Quantity => Item.Quantity;
    public DateTime ReservedAtUtc => Order.CreatedAtUtc;
    public DateTime ExpiresAtUtc => Order.ExpiresAtUtc;
    public DateTime? ClosedAtUtc => Order.ClosedAtUtc;

    public StockReservationState State => Order.Status switch
    {
        OrderStatus.Reserved => StockReservationState.Active,
        OrderStatus.Confirmed => StockReservationState.Consumed,
        OrderStatus.Cancelled or OrderStatus.Expired => StockReservationState.Released,
        _ => throw new InvalidOperationException($"Unsupported order status {Order.Status}.")
    };
}
