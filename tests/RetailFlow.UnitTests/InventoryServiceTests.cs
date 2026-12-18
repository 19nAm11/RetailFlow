using RetailFlow.Application.Catalog;
using RetailFlow.Application.Inventory;
using RetailFlow.Domain.Inventory;
using Xunit;

namespace RetailFlow.UnitTests;

public sealed class InventoryServiceTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime MovementTime = Start.AddMinutes(1);

    [Theory]
    [InlineData(true, 4, 14, 11)]
    [InlineData(true, int.MaxValue - 10, int.MaxValue, int.MaxValue - 3)]
    [InlineData(false, 4, 14, 11)]
    [InlineData(false, -7, 3, 0)]
    public async Task ReceiptAndCorrectionsPreserveReservedUnitsAndRecordBeforeAndAfter(
        bool receipt, int delta, int expectedOnHand, int expectedAvailable)
    {
        var balance = new InventoryBalance(Guid.NewGuid(), Guid.NewGuid(), Start, onHand: 10, reserved: 3);
        var service = new InventoryService(new InMemoryBalance(balance));
        var command = new StockAdjustment(balance.StoreId, balance.ProductId, Guid.NewGuid(), Guid.NewGuid(), delta,
            receipt ? "  Counted stock  " : "CYCLE_COUNT");

        var result = receipt ? await service.ReceiveStockAsync(command, CancellationToken.None)
            : await service.AdjustStockAsync(command, CancellationToken.None);

        Assert.Equal(StockAdjustmentStatus.Applied, result.Status);
        var movement = Assert.IsType<InventoryMovement>(result.Movement);
        Assert.Equal((expectedOnHand, 3, expectedAvailable), (balance.OnHand, balance.Reserved, balance.Available));
        Assert.Equal((10, 3, expectedOnHand, 3), (movement.OnHandBefore, movement.ReservedBefore, movement.OnHandAfter, movement.ReservedAfter));
        Assert.Equal(receipt ? InventoryMovementKind.Receipt : InventoryMovementKind.Correction, movement.Kind);
        Assert.Equal(delta, movement.OnHandDelta);
        Assert.Equal((command.ActorUserId, command.CorrelationId, receipt ? "Counted stock" : "CYCLE_COUNT", MovementTime),
            (movement.ActorUserId, movement.CorrelationId, movement.Reason, movement.OccurredAtUtc));
        Assert.NotNull(movement.EventId);
    }

    [Theory]
    [InlineData(true, 10, 3, 0, StockAdjustmentStatus.InvalidQuantity)]
    [InlineData(true, 10, 3, -1, StockAdjustmentStatus.InvalidQuantity)]
    [InlineData(false, 10, 3, 0, StockAdjustmentStatus.InvalidQuantity)]
    [InlineData(false, 10, 3, -8, StockAdjustmentStatus.InsufficientAvailableStock)]
    [InlineData(false, 1, 0, -2, StockAdjustmentStatus.InsufficientAvailableStock)]
    [InlineData(false, 0, 0, int.MinValue, StockAdjustmentStatus.InsufficientAvailableStock)]
    [InlineData(true, int.MaxValue, 1, 1, StockAdjustmentStatus.QuantityOverflow)]
    [InlineData(false, int.MaxValue, 1, 1, StockAdjustmentStatus.QuantityOverflow)]
    public async Task InvalidQuantitiesLeaveBalanceAndMovementUnchanged(bool receipt, int onHand, int reserved, int delta,
        StockAdjustmentStatus expected)
    {
        var balance = new InventoryBalance(Guid.NewGuid(), Guid.NewGuid(), Start, onHand, reserved);
        var service = new InventoryService(new InMemoryBalance(balance));
        var command = new StockAdjustment(balance.StoreId, balance.ProductId, Guid.NewGuid(), Guid.NewGuid(), delta, "CYCLE_COUNT");

        var result = receipt ? await service.ReceiveStockAsync(command, CancellationToken.None)
            : await service.AdjustStockAsync(command, CancellationToken.None);

        Assert.Equal(expected, result.Status);
        Assert.Null(result.Movement);
        Assert.Equal((onHand, reserved, Start), (balance.OnHand, balance.Reserved, balance.UpdatedAtUtc));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("Bad\0reason")]
    public async Task ReceiptsRequireAnAuditReason(string? reason)
    {
        var balance = new InventoryBalance(Guid.NewGuid(), Guid.NewGuid(), Start);
        var service = new InventoryService(new InMemoryBalance(balance));

        var result = await service.ReceiveStockAsync(
            new StockAdjustment(balance.StoreId, balance.ProductId, Guid.NewGuid(), Guid.NewGuid(), 1, reason), CancellationToken.None);

        Assert.Equal(StockAdjustmentStatus.InvalidReason, result.Status);
        Assert.Null(result.Movement);
        Assert.Equal(0, balance.OnHand);
    }

    private sealed class InMemoryBalance(InventoryBalance balance) : IInventoryPersistence
    {
        public Task<InventoryDetails?> GetStockAsync(Guid storeId, Guid productId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<List<InventoryListItem>> ListStockAsync(Guid storeId, InventoryListOptions options, ProductListPosition? after,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ReorderThresholdStatus> SetReorderThresholdAsync(Guid storeId, Guid productId, int threshold, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<InventoryMovementDetails?> GetMovementAsync(Guid storeId, Guid movementId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<List<InventoryMovementDetails>> ListMovementsAsync(Guid storeId, MovementHistoryOptions options,
            MovementHistoryPosition? after, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<StockAdjustmentResult> AdjustAsync(Guid storeId, Guid productId,
            Func<InventoryBalance, DateTime, StockAdjustmentResult> apply, CancellationToken cancellationToken) =>
            Task.FromResult(apply(balance, MovementTime));
    }
}
