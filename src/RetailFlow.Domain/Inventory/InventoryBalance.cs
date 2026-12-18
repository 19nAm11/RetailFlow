namespace RetailFlow.Domain.Inventory;

public sealed class InventoryBalance
{
    private readonly List<InventoryMovement> _movements = [];

    private InventoryBalance()
    {
    }

    public InventoryBalance(Guid storeId, Guid productId, DateTime updatedAtUtc, int onHand = 0, int reserved = 0, int reorderThreshold = 0)
    {
        if (storeId == Guid.Empty)
        {
            throw new ArgumentException("Store ID is required.", nameof(storeId));
        }

        if (productId == Guid.Empty)
        {
            throw new ArgumentException("Product ID is required.", nameof(productId));
        }

        RequireUtc(updatedAtUtc);
        ValidateQuantities(onHand, reserved);
        ArgumentOutOfRangeException.ThrowIfNegative(reorderThreshold);

        StoreId = storeId;
        ProductId = productId;
        OnHand = onHand;
        Reserved = reserved;
        ReorderThreshold = reorderThreshold;
        UpdatedAtUtc = updatedAtUtc;
    }

    public Guid StoreId { get; private set; }
    public Guid ProductId { get; private set; }
    public int OnHand { get; private set; }
    public int Reserved { get; private set; }
    public int ReorderThreshold { get; private set; }
    public DateTime UpdatedAtUtc { get; private set; }
    public int Available => OnHand - Reserved;

    public InventoryMovement ApplyMovement(
        Guid movementId, InventoryMovementKind kind, int quantity, string? reason, Guid correlationId,
        DateTime occurredAtUtc, Guid? actorUserId = null, string? workerName = null, Guid? orderId = null, Guid? eventId = null)
    {
        var movement = new InventoryMovement(this, movementId, kind, quantity, reason, correlationId, occurredAtUtc,
            actorUserId, workerName, orderId, eventId);
        SetQuantities(movement.OnHandAfter, movement.ReservedAfter, occurredAtUtc);
        _movements.Add(movement);
        return movement;
    }

    public void SetQuantities(int onHand, int reserved, DateTime updatedAtUtc)
    {
        ValidateUpdateTime(updatedAtUtc);
        ValidateQuantities(onHand, reserved);
        if (OnHand == onHand && Reserved == reserved)
        {
            return;
        }

        OnHand = onHand;
        Reserved = reserved;
        UpdatedAtUtc = updatedAtUtc;
    }

    public void SetReorderThreshold(int reorderThreshold, DateTime updatedAtUtc)
    {
        ValidateUpdateTime(updatedAtUtc);
        ArgumentOutOfRangeException.ThrowIfNegative(reorderThreshold);
        if (ReorderThreshold != reorderThreshold)
        {
            ReorderThreshold = reorderThreshold;
            UpdatedAtUtc = updatedAtUtc;
        }
    }

    private static void ValidateQuantities(int onHand, int reserved)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(onHand);
        ArgumentOutOfRangeException.ThrowIfNegative(reserved);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(reserved, onHand);
    }

    private void ValidateUpdateTime(DateTime updatedAtUtc)
    {
        RequireUtc(updatedAtUtc);
        if (updatedAtUtc < UpdatedAtUtc)
        {
            throw new ArgumentException("Inventory update time cannot precede the last update.", nameof(updatedAtUtc));
        }
    }

    private static void RequireUtc(DateTime updatedAtUtc)
    {
        if (updatedAtUtc.Kind != DateTimeKind.Utc)
        {
            throw new ArgumentException("Inventory update time must use UTC.", nameof(updatedAtUtc));
        }
    }
}
