using RetailFlow.Domain.Inventory;
using Xunit;
using static RetailFlow.Tests.Shared.RetailFixture;

namespace RetailFlow.UnitTests;

public sealed class InventoryBalanceTests
{
    [Theory]
    [InlineData(InventoryMovementKind.Release, false, null)]
    [InlineData(InventoryMovementKind.Release, true, "order-expiry")]
    [InlineData(InventoryMovementKind.Confirm, false, "order-expiry")]
    [InlineData(InventoryMovementKind.Reserve, false, "order-expiry")]
    public void AmbiguousOrUnauthorizedActorCannotMoveStock(InventoryMovementKind kind, bool user, string? worker)
    {
        var stock = BuildBalance(10, 3);
        var failure = Assert.Throws<ArgumentException>(() =>
            stock.ApplyMovement(ClosingMovementId, kind, 2, null, ClosingCorrelationId, ExpiresAt,
                user ? CreatorId : null, worker, OrderId, ClosingEventId));
        Assert.Equal("actorUserId", failure.ParamName);
        Assert.Equal((10, 3, CreatedAt), (stock.OnHand, stock.Reserved, stock.UpdatedAtUtc));
    }

    [Fact]
    public void ExpiryReleasesOnlyTheHeldQuantityAndRetainsTheWorkerAndOrderTrace()
    {
        var stock = BuildBalance(10, 3);
        var release = stock.ApplyMovement(ClosingMovementId, InventoryMovementKind.Release, 2, null,
            ClosingCorrelationId, ExpiresAt, workerName: "order-expiry", orderId: OrderId, eventId: ClosingEventId);

        Assert.Null(release.ActorUserId);
        Assert.Equal(("order-expiry", OrderId, ClosingEventId, ClosingCorrelationId),
            (release.WorkerName, release.OrderId, release.EventId, release.CorrelationId));
        Assert.Equal((0, -2), (release.OnHandDelta, release.ReservedDelta));
        Assert.Equal((10, 1, 9, ExpiresAt), (stock.OnHand, stock.Reserved, stock.Available, stock.UpdatedAtUtc));
    }

    [Theory]
    [InlineData(InventoryMovementKind.Reserve, false, false)]
    [InlineData(InventoryMovementKind.Reserve, true, false)]
    [InlineData(InventoryMovementKind.Confirm, false, true)]
    [InlineData(InventoryMovementKind.Release, true, false)]
    [InlineData(InventoryMovementKind.Receipt, true, true)]
    public void InconsistentOrderAndEventLinksCannotChangeTheBalance(InventoryMovementKind kind, bool order, bool eventId)
    {
        var stock = BuildBalance(10, 3);
        var failure = Assert.Throws<ArgumentException>(() =>
            stock.ApplyMovement(ReserveMovementId, kind, 1, "DELIVERY", CorrelationId, CreatedAt.AddMinutes(1),
                CreatorId, orderId: order ? OrderId : null, eventId: eventId ? ReserveEventId : null));
        Assert.Equal("orderId", failure.ParamName);
        Assert.Equal((10, 3, CreatedAt), (stock.OnHand, stock.Reserved, stock.UpdatedAtUtc));
    }

    [Fact]
    public void ThresholdEditPreservesHoldsAndRejectsOlderStockChanges()
    {
        var stock = BuildBalance(10, 3);
        var changed = CreatedAt.AddMinutes(1);
        stock.SetReorderThreshold(7, changed);
        stock.SetReorderThreshold(7, changed.AddMinutes(1));
        stock.SetQuantities(10, 3, changed.AddMinutes(2));

        Assert.Throws<ArgumentException>(() => stock.SetQuantities(12, 0, CreatedAt));
        Assert.Throws<ArgumentException>(() => stock.SetReorderThreshold(0, CreatedAt));
        Assert.Throws<ArgumentOutOfRangeException>(() => stock.SetReorderThreshold(-1, changed));
        Assert.Equal((10, 3, 7, changed), (stock.OnHand, stock.Reserved, stock.ReorderThreshold, stock.UpdatedAtUtc));
    }

    [Theory]
    [InlineData(-1, 0, "onHand")]
    [InlineData(10, -1, "reserved")]
    [InlineData(10, 11, "reserved")]
    public void InvalidQuantitiesAreRejectedOnCreationAndLeaveExistingStockUnchanged(
        int onHand, int reserved, string invalidField)
    {
        var stock = BuildBalance(onHand: 10, reserved: 3);

        Assert.Equal(invalidField, Assert.Throws<ArgumentOutOfRangeException>(() =>
            BuildBalance(onHand, reserved)).ParamName);
        Assert.Equal(invalidField, Assert.Throws<ArgumentOutOfRangeException>(() =>
            stock.SetQuantities(onHand, reserved, CreatedAt.AddMinutes(1))).ParamName);
        Assert.Equal((10, 3, 7, CreatedAt), (stock.OnHand, stock.Reserved, stock.Available, stock.UpdatedAtUtc));
    }

    [Theory]
    [InlineData(InventoryMovementKind.Reserve, 0)]
    [InlineData(InventoryMovementKind.Reserve, -1)]
    [InlineData(InventoryMovementKind.Confirm, 0)]
    [InlineData(InventoryMovementKind.Confirm, -1)]
    [InlineData(InventoryMovementKind.Release, 0)]
    [InlineData(InventoryMovementKind.Release, -1)]
    public void OrderMovementsRequirePositiveQuantities(InventoryMovementKind kind, int quantity)
    {
        var stock = BuildBalance(onHand: 10, reserved: 3);

        var failure = Assert.Throws<ArgumentOutOfRangeException>(() => Apply(stock, kind, quantity));

        Assert.Equal("quantity", failure.ParamName);
        Assert.Equal((10, 3, 7, CreatedAt), (stock.OnHand, stock.Reserved, stock.Available, stock.UpdatedAtUtc));
    }

    [Theory]
    [InlineData(InventoryMovementKind.Reserve, 7, 10, 10, 0)]
    [InlineData(InventoryMovementKind.Confirm, 3, 7, 0, 7)]
    [InlineData(InventoryMovementKind.Release, 3, 10, 0, 10)]
    public void OrderMovementAcceptsTheLastEligibleUnitButRejectsOneMore(
        InventoryMovementKind kind, int limit, int onHand, int reserved, int available)
    {
        var stock = BuildBalance(onHand: 10, reserved: 3);
        Assert.Throws<ArgumentOutOfRangeException>(() => Apply(stock, kind, limit + 1));
        Assert.Equal((10, 3, 7, CreatedAt), (stock.OnHand, stock.Reserved, stock.Available, stock.UpdatedAtUtc));

        var movement = Apply(stock, kind, limit);

        Assert.Equal((10, 3), (movement.OnHandBefore, movement.ReservedBefore));
        Assert.Equal((onHand, reserved), (movement.OnHandAfter, movement.ReservedAfter));
        Assert.Equal((onHand, reserved, available), (stock.OnHand, stock.Reserved, stock.Available));
    }

    [Fact]
    public void ReservationOverflowLeavesTheExistingHoldIntact()
    {
        var stock = BuildBalance(onHand: int.MaxValue, reserved: int.MaxValue);

        Assert.Throws<OverflowException>(() => Apply(stock, InventoryMovementKind.Reserve, 1));

        Assert.Equal((int.MaxValue, int.MaxValue, 0, CreatedAt),
            (stock.OnHand, stock.Reserved, stock.Available, stock.UpdatedAtUtc));
    }

    private static InventoryMovement Apply(InventoryBalance stock, InventoryMovementKind kind, int quantity) =>
        stock.ApplyMovement(ReserveMovementId, kind, quantity, null, CorrelationId, CreatedAt.AddMinutes(1),
            actorUserId: CreatorId, orderId: OrderId, eventId: ReserveEventId);
}
