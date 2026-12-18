using RetailFlow.Application.Catalog;
using RetailFlow.Domain.Inventory;

namespace RetailFlow.Application.Inventory;

public sealed record InventoryDetails(Guid StoreId, Guid ProductId, string Sku, int OnHand, int Reserved, int Available,
    DateTime? UpdatedAt, int? ReorderThreshold)
{
    public bool IsLowStock => ReorderThreshold is { } threshold && Available <= threshold;
}

public sealed record InventoryListItem(Guid StoreId, Guid ProductId, string Sku, string Name, decimal UnitPrice,
    string Currency, bool IsActive, int OnHand, int Reserved, int Available, DateTime UpdatedAt, int ReorderThreshold)
{
    public bool IsLowStock => Available <= ReorderThreshold;
}

public sealed record InventoryListOptions(string? Sku, string? Search, bool SortByName, bool Descending, int Limit,
    bool LowStockOnly = false, Guid? ProductId = null)
{
    public bool StrictlyBelowThreshold { get; init; }
}

public sealed record InventoryMovementDetails(InventoryMovement Movement, string Sku);

public sealed record MovementHistoryOptions(Guid? ProductId, Guid? OrderId, InventoryMovementKind? Kind, bool? ByWorker,
    DateTime? OccurredFrom, DateTime? OccurredBefore, bool Descending, int Limit);

public sealed record MovementHistoryPosition(DateTime OccurredAt, Guid Id);

public sealed record StockAdjustment(Guid StoreId, Guid ProductId, Guid ActorUserId, Guid CorrelationId, int QuantityDelta, string? Reason);

public enum StockAdjustmentStatus
{
    Applied,
    InvalidIdentifiers,
    InvalidQuantity,
    InvalidReason,
    StoreNotFound,
    StoreInactive,
    ProductNotFound,
    InsufficientAvailableStock,
    QuantityOverflow,
    UpdateConflict
}

public sealed record StockAdjustmentResult(StockAdjustmentStatus Status, InventoryMovement? Movement = null, string? Sku = null);

public enum ReorderThresholdStatus
{
    Applied,
    InvalidThreshold,
    StoreUnavailable,
    BalanceNotFound,
    UpdateConflict
}

public interface IInventoryPersistence
{
    Task<InventoryDetails?> GetStockAsync(Guid storeId, Guid productId, CancellationToken cancellationToken);

    Task<List<InventoryListItem>> ListStockAsync(Guid storeId, InventoryListOptions options, ProductListPosition? after,
        CancellationToken cancellationToken);

    Task<ReorderThresholdStatus> SetReorderThresholdAsync(Guid storeId, Guid productId, int threshold, CancellationToken cancellationToken);

    Task<InventoryMovementDetails?> GetMovementAsync(Guid storeId, Guid movementId, CancellationToken cancellationToken);

    Task<List<InventoryMovementDetails>> ListMovementsAsync(Guid storeId, MovementHistoryOptions options,
        MovementHistoryPosition? after, CancellationToken cancellationToken);

    /// <summary>Applies a decision to the current balance and commits its movement and event together on success.</summary>
    Task<StockAdjustmentResult> AdjustAsync(Guid storeId, Guid productId,
        Func<InventoryBalance, DateTime, StockAdjustmentResult> apply, CancellationToken cancellationToken);
}

/// <summary>Inventory use cases for callers that have already authorized the actor and store.</summary>
public sealed class InventoryService(IInventoryPersistence inventory)
{
    public const int MaxReasonCodeLength = 64;

    public Task<InventoryDetails?> GetStockAsync(Guid storeId, Guid productId, CancellationToken cancellationToken) =>
        inventory.GetStockAsync(storeId, productId, cancellationToken);

    public Task<List<InventoryListItem>> ListStockAsync(Guid storeId, InventoryListOptions options, ProductListPosition? after,
        CancellationToken cancellationToken) => inventory.ListStockAsync(storeId, options, after, cancellationToken);

    public Task<ReorderThresholdStatus> SetReorderThresholdAsync(Guid storeId, Guid productId, int threshold, CancellationToken cancellationToken) =>
        threshold < 0 ? Task.FromResult(ReorderThresholdStatus.InvalidThreshold)
            : inventory.SetReorderThresholdAsync(storeId, productId, threshold, cancellationToken);

    public Task<InventoryMovementDetails?> GetMovementAsync(Guid storeId, Guid movementId, CancellationToken cancellationToken) =>
        inventory.GetMovementAsync(storeId, movementId, cancellationToken);

    public Task<List<InventoryMovementDetails>> ListMovementsAsync(Guid storeId, MovementHistoryOptions options,
        MovementHistoryPosition? after, CancellationToken cancellationToken) =>
        inventory.ListMovementsAsync(storeId, options, after, cancellationToken);

    public Task<StockAdjustmentResult> ReceiveStockAsync(StockAdjustment command, CancellationToken cancellationToken) =>
        ApplyAsync(command, InventoryMovementKind.Receipt, cancellationToken);

    public Task<StockAdjustmentResult> AdjustStockAsync(StockAdjustment command, CancellationToken cancellationToken) =>
        ApplyAsync(command, InventoryMovementKind.Correction, cancellationToken);

    public static bool IsValidReasonCode(string? code) => !string.IsNullOrEmpty(code) && code.Length <= MaxReasonCodeLength &&
        char.IsAsciiLetterUpper(code[0]) && code.All(character => char.IsAsciiLetterUpper(character) || char.IsAsciiDigit(character) || character == '_');

    private Task<StockAdjustmentResult> ApplyAsync(StockAdjustment command, InventoryMovementKind kind, CancellationToken cancellationToken)
    {
        if (command.StoreId == Guid.Empty || command.ProductId == Guid.Empty || command.ActorUserId == Guid.Empty ||
            command.CorrelationId == Guid.Empty)
        {
            return Task.FromResult(new StockAdjustmentResult(StockAdjustmentStatus.InvalidIdentifiers));
        }

        var receipt = kind == InventoryMovementKind.Receipt;
        if (command.QuantityDelta == 0 || (receipt && command.QuantityDelta < 0))
        {
            return Task.FromResult(new StockAdjustmentResult(StockAdjustmentStatus.InvalidQuantity));
        }

        var validReason = receipt ? InventoryMovement.IsValidReceiptReason(command.Reason) : IsValidReasonCode(command.Reason);
        if (!validReason)
        {
            return Task.FromResult(new StockAdjustmentResult(StockAdjustmentStatus.InvalidReason));
        }

        var movementId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        return inventory.AdjustAsync(command.StoreId, command.ProductId, (balance, occurredAt) =>
        {
            var onHandAfter = (long)balance.OnHand + command.QuantityDelta;
            if (onHandAfter < balance.Reserved)
            {
                return new StockAdjustmentResult(StockAdjustmentStatus.InsufficientAvailableStock);
            }

            if (onHandAfter > int.MaxValue)
            {
                return new StockAdjustmentResult(StockAdjustmentStatus.QuantityOverflow);
            }

            var movement = balance.ApplyMovement(movementId, kind, command.QuantityDelta, command.Reason, command.CorrelationId,
                occurredAt, actorUserId: command.ActorUserId, eventId: eventId);
            return new StockAdjustmentResult(StockAdjustmentStatus.Applied, movement);
        }, cancellationToken);
    }
}
