using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using Xunit;

namespace RetailFlow.UnitTests;

public sealed class StockReservationTests
{
    private static readonly DateTime CreatedAt = new(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime ExpiresAt = CreatedAt.AddMinutes(15);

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
        var differentStore = new InventoryBalance(Guid.NewGuid(), inventory.ProductId, CreatedAt);
        var differentProduct = new InventoryBalance(inventory.StoreId, Guid.NewGuid(), CreatedAt);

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
        var inventory = new InventoryBalance(Guid.NewGuid(), Guid.NewGuid(), CreatedAt, onHand: 10);
        var order = new Order(Guid.NewGuid(), inventory.StoreId, Guid.NewGuid(), CreatedAt, ExpiresAt,
            [new OrderItem(inventory.ProductId, 3, 1m)]);
        return (order, inventory);
    }
}
