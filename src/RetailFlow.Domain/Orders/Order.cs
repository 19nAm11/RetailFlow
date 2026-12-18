using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;

namespace RetailFlow.Domain.Orders;

public enum OrderStatus
{
    Reserved,
    Confirmed,
    Cancelled,
    Expired
}

public sealed class Order
{
    public const decimal MaxTotalAmount = 9_999_999_999_999_999.99m;
    private readonly List<OrderItem> _items = [];

    private Order()
    {
        Items = _items.AsReadOnly();
    }

    public Order(Guid id, Guid storeId, Guid createdByUserId, DateTime createdAtUtc, DateTime expiresAtUtc,
        IEnumerable<OrderItem> items) : this()
    {
        RequireId(id, nameof(id));
        RequireId(storeId, nameof(storeId));
        RequireId(createdByUserId, nameof(createdByUserId));
        RequireUtc(createdAtUtc, nameof(createdAtUtc));
        RequireUtc(expiresAtUtc, nameof(expiresAtUtc));
        if (expiresAtUtc <= createdAtUtc)
        {
            throw new ArgumentOutOfRangeException(nameof(expiresAtUtc), "Order expiry must follow creation.");
        }

        ArgumentNullException.ThrowIfNull(items);
        var productIds = new HashSet<Guid>();
        var totalAmount = 0m;
        foreach (var item in items)
        {
            if (item is null || !productIds.Add(item.ProductId))
            {
                throw new ArgumentException("Order items must be present and use distinct products.", nameof(items));
            }

            totalAmount += item.LineTotal;
            if (totalAmount > MaxTotalAmount)
            {
                throw new ArgumentOutOfRangeException(nameof(items), "Order total exceeds the supported amount.");
            }

            _items.Add(item);
        }

        if (_items.Count == 0)
        {
            throw new ArgumentException("An order requires at least one item.", nameof(items));
        }

        Id = id;
        StoreId = storeId;
        CreatedByUserId = createdByUserId;
        CreatedAtUtc = createdAtUtc;
        ExpiresAtUtc = expiresAtUtc;
        TotalAmount = totalAmount;
        Status = OrderStatus.Reserved;
    }

    public Guid Id { get; private set; }
    public Guid StoreId { get; private set; }
    public Guid CreatedByUserId { get; private set; }
    public OrderStatus Status { get; private set; }
    public decimal TotalAmount { get; private set; }
    public string Currency { get; private set; } = Product.UsdCurrency;
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime ExpiresAtUtc { get; private set; }
    public DateTime? ClosedAtUtc { get; private set; }
    public Guid? ClosedByUserId { get; private set; }
    public DateTime UpdatedAtUtc => ClosedAtUtc ?? CreatedAtUtc;
    public IReadOnlyList<OrderItem> Items { get; }

    public bool Confirm(Guid actorUserId, DateTime decisionAtUtc) => Confirm(actorUserId, decisionAtUtc, out _);

    public bool Confirm(Guid actorUserId, DateTime decisionAtUtc, out InventoryMovementKind? movementKind) =>
        Close(OrderStatus.Confirmed, actorUserId, decisionAtUtc, out movementKind);

    public bool Cancel(Guid actorUserId, DateTime decisionAtUtc) => Cancel(actorUserId, decisionAtUtc, out _);

    public bool Cancel(Guid actorUserId, DateTime decisionAtUtc, out InventoryMovementKind? movementKind) =>
        Close(OrderStatus.Cancelled, actorUserId, decisionAtUtc, out movementKind);

    public bool Expire(DateTime decisionAtUtc) => Expire(decisionAtUtc, out _);

    public bool Expire(DateTime decisionAtUtc, out InventoryMovementKind? movementKind) =>
        Close(OrderStatus.Expired, null, decisionAtUtc, out movementKind);

    private bool Close(OrderStatus targetStatus, Guid? actorUserId, DateTime decisionAtUtc, out InventoryMovementKind? movementKind)
    {
        movementKind = null;
        if (actorUserId is Guid userId)
        {
            RequireId(userId, nameof(actorUserId));
        }

        RequireUtc(decisionAtUtc, nameof(decisionAtUtc));
        if (decisionAtUtc < CreatedAtUtc)
        {
            throw new ArgumentOutOfRangeException(nameof(decisionAtUtc), "Order decision time cannot precede creation.");
        }

        if (Status == targetStatus)
        {
            return false;
        }

        if (Status != OrderStatus.Reserved)
        {
            throw new InvalidOperationException($"An order in status {Status} cannot transition to {targetStatus}.");
        }

        if (targetStatus == OrderStatus.Expired)
        {
            if (decisionAtUtc < ExpiresAtUtc)
            {
                throw new InvalidOperationException("Order expiry requires reaching the deadline.");
            }
        }
        else if (decisionAtUtc >= ExpiresAtUtc)
        {
            throw new InvalidOperationException("Order confirmation and cancellation require a decision before expiry.");
        }

        Status = targetStatus;
        ClosedByUserId = actorUserId;
        ClosedAtUtc = decisionAtUtc;
        movementKind = targetStatus == OrderStatus.Confirmed ? InventoryMovementKind.Confirm : InventoryMovementKind.Release;
        return true;
    }

    private static void RequireId(Guid id, string parameterName)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("A nonempty ID is required.", parameterName);
        }
    }

    private static void RequireUtc(DateTime timestamp, string parameterName)
    {
        if (timestamp.Kind != DateTimeKind.Utc)
        {
            throw new ArgumentException("Order timestamps must use UTC.", parameterName);
        }
    }
}
