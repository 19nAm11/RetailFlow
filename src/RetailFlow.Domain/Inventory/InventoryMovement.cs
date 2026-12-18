namespace RetailFlow.Domain.Inventory;

public enum InventoryMovementKind
{
    Receipt,
    Correction,
    Confirm,
    Release,
    Reserve
}

public sealed class InventoryMovement
{
    public const int MaxReasonLength = 500;
    public const int MaxWorkerNameLength = 64;

    private InventoryMovement()
    {
    }

    internal InventoryMovement(InventoryBalance balance, Guid movementId, InventoryMovementKind kind, int quantity,
        string? reason, Guid correlationId, DateTime occurredAtUtc, Guid? actorUserId, string? workerName,
        Guid? orderId, Guid? eventId)
    {
        if (movementId == Guid.Empty)
        {
            throw new ArgumentException("Movement ID is required.", nameof(movementId));
        }

        if (correlationId == Guid.Empty)
        {
            throw new ArgumentException("Correlation ID is required.", nameof(correlationId));
        }

        var isOrderMovement = kind is InventoryMovementKind.Reserve or InventoryMovementKind.Confirm or InventoryMovementKind.Release;
        if (orderId == Guid.Empty || eventId == Guid.Empty || (orderId.HasValue && !eventId.HasValue) ||
            (eventId.HasValue && isOrderMovement != orderId.HasValue) ||
            (kind == InventoryMovementKind.Reserve && !orderId.HasValue))
        {
            throw new ArgumentException("An order movement linked to an event requires both order and event IDs.", nameof(orderId));
        }

        Reason = NormalizeText(reason, MaxReasonLength, nameof(reason));
        if (Reason is null && kind is (InventoryMovementKind.Receipt or InventoryMovementKind.Correction))
        {
            throw new ArgumentException("A receipt or correction requires a reason.", nameof(reason));
        }

        WorkerName = NormalizeText(workerName, MaxWorkerNameLength, nameof(workerName));
        if (actorUserId == Guid.Empty || (actorUserId is null) == (WorkerName is null) ||
            (WorkerName is not null && kind != InventoryMovementKind.Release))
        {
            throw new ArgumentException("Specify one user actor or, for a reservation release, one worker.", nameof(actorUserId));
        }

        if (kind == InventoryMovementKind.Correction)
        {
            ArgumentOutOfRangeException.ThrowIfZero(quantity);
        }
        else
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quantity);
        }

        Id = movementId;
        StoreId = balance.StoreId;
        ProductId = balance.ProductId;
        Kind = kind;
        CorrelationId = correlationId;
        OrderId = orderId;
        EventId = eventId;
        OccurredAtUtc = occurredAtUtc;
        ActorUserId = actorUserId;
        OnHandBefore = balance.OnHand;
        ReservedBefore = balance.Reserved;
        (OnHandAfter, ReservedAfter) = kind switch
        {
            InventoryMovementKind.Receipt or InventoryMovementKind.Correction => (checked(OnHandBefore + quantity), ReservedBefore),
            InventoryMovementKind.Confirm => (OnHandBefore - quantity, ReservedBefore - quantity),
            InventoryMovementKind.Release => (OnHandBefore, ReservedBefore - quantity),
            InventoryMovementKind.Reserve => (OnHandBefore, checked(ReservedBefore + quantity)),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
    }

    public Guid Id { get; private set; }
    public Guid StoreId { get; private set; }
    public Guid ProductId { get; private set; }
    public InventoryMovementKind Kind { get; private set; }
    public string? Reason { get; private set; }
    public Guid? ActorUserId { get; private set; }
    public string? WorkerName { get; private set; }
    public Guid CorrelationId { get; private set; }
    public Guid? OrderId { get; private set; }
    public Guid? EventId { get; private set; }
    public DateTime OccurredAtUtc { get; private set; }
    public int OnHandBefore { get; private set; }
    public int OnHandAfter { get; private set; }
    public int ReservedBefore { get; private set; }
    public int ReservedAfter { get; private set; }
    public int OnHandDelta => OnHandAfter - OnHandBefore;
    public int ReservedDelta => ReservedAfter - ReservedBefore;

    public static bool IsValidReceiptReason(string? reason) => !string.IsNullOrWhiteSpace(reason) &&
        IsValidText(reason.Trim(), MaxReasonLength);

    private static string? NormalizeText(string? value, int maxLength, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (!IsValidText(trimmed, maxLength))
        {
            throw new ArgumentException($"Value must be at most {maxLength} characters and cannot contain control characters.", parameterName);
        }

        return trimmed;
    }

    private static bool IsValidText(string value, int maxLength) => value.Length <= maxLength && !value.Any(char.IsControl);
}
