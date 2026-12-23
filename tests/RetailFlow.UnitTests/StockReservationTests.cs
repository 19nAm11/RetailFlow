using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using Xunit;
using static RetailFlow.Tests.Shared.RetailFixture;

namespace RetailFlow.UnitTests;

public sealed class StockReservationTests
{
    [Fact]
    public void FailedManualDecisionsAtTheDeadlineLeaveTheHoldForLateWorkerExpiry()
    {
        var deadline = CreatedAt.AddMinutes(7).AddMicroseconds(1);
        var order = BuildOrder(expiresAt: deadline);
        var hold = new StockReservation(order, BuildBalance(onHand: 1));

        Assert.Throws<InvalidOperationException>(() => order.Expire(deadline.AddMicroseconds(-1)));
        Assert.Throws<InvalidOperationException>(() => order.Confirm(ClosingUserId, deadline));
        Assert.Throws<InvalidOperationException>(() => order.Cancel(ClosingUserId, deadline));
        Assert.Equal(StockReservationState.Active, hold.State);
        Assert.Equal(deadline, hold.ExpiresAtUtc);
        Assert.Null(hold.ClosedAtUtc);

        var recoveredAt = deadline.AddHours(2);
        Assert.True(order.Expire(recoveredAt, out var movement));
        Assert.Equal(InventoryMovementKind.Release, movement);
        Assert.False(order.Expire(recoveredAt.AddMinutes(1), out var replay));
        Assert.Null(replay);
        Assert.Null(order.ClosedByUserId);
        Assert.Equal(StockReservationState.Released, hold.State);
        Assert.Equal(deadline, hold.ExpiresAtUtc);
        Assert.Equal(recoveredAt, hold.ClosedAtUtc);
    }

    [Fact]
    public void ReservationUsesItsOrderLineAndOriginalDeadline()
    {
        var (order, inventory) = CreateBalanceAndOrder();
        var reservation = new StockReservation(order, inventory);

        Assert.Equal(order.Id, reservation.OrderId);
        Assert.Equal(inventory.StoreId, reservation.StoreId);
        Assert.Equal(inventory.ProductId, reservation.ProductId);
        Assert.Same(Assert.Single(order.Items), reservation.Item);
        Assert.Equal(3, reservation.Quantity);
        Assert.Equal(CreatedAt, reservation.ReservedAtUtc);
        Assert.Equal(ExpiresAt, reservation.ExpiresAtUtc);
        Assert.Null(reservation.ClosedAtUtc);
        Assert.Equal(StockReservationState.Active, reservation.State);
    }

    [Fact]
    public void InventoryMustMatchTheOrderStoreAndProduct()
    {
        var (order, inventory) = CreateBalanceAndOrder();
        var differentStore = new InventoryBalance(OtherStoreId, inventory.ProductId, CreatedAt);
        var differentProduct = new InventoryBalance(inventory.StoreId, ProductId(2), CreatedAt);

        Assert.Equal("inventory", Assert.Throws<ArgumentException>(() => new StockReservation(order, differentStore)).ParamName);
        Assert.Equal("inventory", Assert.Throws<ArgumentException>(() => new StockReservation(order, differentProduct)).ParamName);
    }

    [Fact]
    public void CancellingReleasesTheReservationOnceAndPreventsConsumption()
    {
        var (order, inventory) = CreateBalanceAndOrder();
        var reservation = new StockReservation(order, inventory);
        var closedAt = CreatedAt.AddMinutes(1);

        Assert.True(order.Cancel(order.CreatedByUserId, closedAt));
        Assert.False(order.Cancel(order.CreatedByUserId, ExpiresAt));
        Assert.Throws<InvalidOperationException>(() => order.Confirm(order.CreatedByUserId, closedAt));
        Assert.Throws<InvalidOperationException>(() => new StockReservation(order, inventory));
        Assert.Equal(StockReservationState.Released, reservation.State);
        Assert.Equal(closedAt, reservation.ClosedAtUtc);
    }

    [Fact]
    public void ConfirmingConsumesTheReservationOnceAndPreventsRelease()
    {
        var (order, inventory) = CreateBalanceAndOrder();
        var reservation = new StockReservation(order, inventory);
        var closedAt = CreatedAt.AddMinutes(1);

        Assert.True(order.Confirm(order.CreatedByUserId, closedAt));
        Assert.False(order.Confirm(order.CreatedByUserId, ExpiresAt));
        Assert.Throws<InvalidOperationException>(() => order.Cancel(order.CreatedByUserId, closedAt));
        Assert.Equal(StockReservationState.Consumed, reservation.State);
        Assert.Equal(closedAt, reservation.ClosedAtUtc);
    }

    [Fact]
    public void ReservationRemainsActiveUntilExpiryCommitsThroughItsOrder()
    {
        var (order, inventory) = CreateBalanceAndOrder();
        var reservation = new StockReservation(order, inventory);

        Assert.Throws<InvalidOperationException>(() => order.Expire(ExpiresAt.AddTicks(-1)));
        Assert.Throws<InvalidOperationException>(() => order.Cancel(order.CreatedByUserId, ExpiresAt));
        Assert.Equal(StockReservationState.Active, reservation.State);
        Assert.True(order.Expire(ExpiresAt));
        Assert.False(order.Expire(ExpiresAt.AddMinutes(1)));
        Assert.Equal(StockReservationState.Released, reservation.State);
        Assert.Equal(ExpiresAt, reservation.ClosedAtUtc);
    }

    private static (Order Order, InventoryBalance Inventory) CreateBalanceAndOrder()
    {
        var inventory = BuildBalance(onHand: 10);
        var order = BuildOrder([new OrderItem(inventory.ProductId, 3, 1m)]);
        return (order, inventory);
    }
}
