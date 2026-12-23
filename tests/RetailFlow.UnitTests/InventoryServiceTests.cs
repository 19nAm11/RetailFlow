using RetailFlow.Application.Catalog;
using RetailFlow.Application.Inventory;
using RetailFlow.Domain.Inventory;
using Xunit;
using static RetailFlow.Tests.Shared.RetailFixture;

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
        var balance = BuildBalance(onHand: 10, reserved: 3, updatedAt: Start);
        var service = new InventoryService(new InMemoryBalance(balance));
        var command = new StockAdjustment(balance.StoreId, balance.ProductId, CreatorId, CorrelationId, delta,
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
        var balance = BuildBalance(onHand, reserved, updatedAt: Start);
        var service = new InventoryService(new InMemoryBalance(balance));
        var command = new StockAdjustment(balance.StoreId, balance.ProductId, CreatorId, CorrelationId, delta, "CYCLE_COUNT");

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
        var balance = BuildBalance(onHand: 0, updatedAt: Start);
        var service = new InventoryService(new InMemoryBalance(balance));

        var result = await service.ReceiveStockAsync(
            new StockAdjustment(balance.StoreId, balance.ProductId, CreatorId, CorrelationId, 1, reason), CancellationToken.None);

        Assert.Equal(StockAdjustmentStatus.InvalidReason, result.Status);
        Assert.Null(result.Movement);
        Assert.Equal(0, balance.OnHand);
    }

    [Fact]
    public async Task MissingScopeOrAuditIdentityCannotReachTheAdjustmentTransaction()
    {
        var balance = BuildBalance(10, 3, updatedAt: Start);
        var persistence = new InMemoryBalance(balance);
        var service = new InventoryService(persistence);
        var valid = new StockAdjustment(balance.StoreId, balance.ProductId, CreatorId, CorrelationId, -1, "STOCK_COUNT");
        foreach (var command in new[]
        {
            valid with { StoreId = Guid.Empty }, valid with { ProductId = Guid.Empty },
            valid with { ActorUserId = Guid.Empty }, valid with { CorrelationId = Guid.Empty }
        })
        {
            var result = await service.AdjustStockAsync(command, CancellationToken.None);
            Assert.Equal(StockAdjustmentStatus.InvalidIdentifiers, result.Status);
            Assert.Null(result.Movement);
        }
        Assert.Equal(0, persistence.Attempts);
        Assert.Equal((10, 3, Start), (balance.OnHand, balance.Reserved, balance.UpdatedAtUtc));
    }

    [Fact]
    public async Task ManualCorrectionRequiresAnAuditCodeEvenWhenTheSameTextIsValidForReceipts()
    {
        var balance = BuildBalance(10, 3, updatedAt: Start);
        var persistence = new InMemoryBalance(balance);
        var service = new InventoryService(persistence);
        var command = new StockAdjustment(balance.StoreId, balance.ProductId, CreatorId, CorrelationId, 1, "Counted stock");
        foreach (var invalid in new[] { null, command.Reason, "1COUNT", "COUNT-LOSS", new string('A', 65) })
        {
            var rejected = await service.AdjustStockAsync(command with { Reason = invalid }, CancellationToken.None);
            Assert.Equal(StockAdjustmentStatus.InvalidReason, rejected.Status);
            Assert.Null(rejected.Movement);
        }
        Assert.Equal(0, persistence.Attempts);
        var receipt = await service.ReceiveStockAsync(command, CancellationToken.None);
        Assert.Equal(StockAdjustmentStatus.Applied, receipt.Status);
        Assert.Equal("Counted stock", receipt.Movement!.Reason);
        Assert.Equal((11, 3), (balance.OnHand, balance.Reserved));
    }

    private sealed class InMemoryBalance(InventoryBalance balance) : IInventoryPersistence
    {
        public int Attempts { get; private set; }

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
            Func<InventoryBalance, DateTime, StockAdjustmentResult> apply, CancellationToken cancellationToken)
        {
            Attempts++;
            return Task.FromResult(apply(balance, MovementTime));
        }
    }
}
