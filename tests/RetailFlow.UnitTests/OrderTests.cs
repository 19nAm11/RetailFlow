using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using Xunit;
using static RetailFlow.Tests.Shared.RetailFixture;

namespace RetailFlow.UnitTests;

public sealed class OrderTests
{
    [Fact]
    public void NewOrderStartsReservedAndCalculatesExactUsdTotalsFromItsSnapshots()
    {
        var id = OrderId;
        var product = new Product(ProductId(1), "RF-001", "Bottle", null, 19.99m, CreatedAt);
        var order = new Order(id, StoreId, CreatorId, CreatedAt, ExpiresAt,
            [new OrderItem(product.Id, 3, product.UnitPrice), new OrderItem(ProductId(2), 2, 0.05m)]);

        product.SetUnitPrice(21.49m, CreatedAt.AddMinutes(1));

        Assert.Equal(id, order.Id);
        Assert.Equal(StoreId, order.StoreId);
        Assert.Equal(CreatorId, order.CreatedByUserId);
        Assert.Equal(OrderStatus.Reserved, order.Status);
        Assert.Equal(CreatedAt, order.CreatedAtUtc);
        Assert.Equal(CreatedAt, order.UpdatedAtUtc);
        Assert.Equal(ExpiresAt, order.ExpiresAtUtc);
        Assert.Null(order.ClosedAtUtc);
        Assert.Null(order.ClosedByUserId);
        Assert.Equal("USD", order.Currency);
        Assert.Equal(product.Id, order.Items[0].ProductId);
        Assert.Equal(3, order.Items[0].Quantity);
        Assert.Equal(19.99m, order.Items[0].UnitPrice);
        Assert.Equal(59.97m, order.Items[0].LineTotal);
        Assert.Equal(0.10m, order.Items[1].LineTotal);
        Assert.Equal(60.07m, order.TotalAmount);
    }

    [Fact]
    public void ClosingOneOrderDoesNotAffectAnotherBuildOfTheSameFixture()
    {
        var first = BuildOrder();
        var second = BuildOrder();
        Assert.Equal(first.Id, second.Id);
        Assert.NotSame(first.Items[0], second.Items[0]);

        Assert.True(first.Confirm(ClosingUserId, CreatedAt));
        AssertStillReserved(second);
        Assert.True(second.Cancel(ClosingUserId, CreatedAt));
        Assert.Equal(OrderStatus.Confirmed, first.Status);
    }

    [Theory]
    [InlineData(OrderStatus.Confirmed, StockReservationState.Consumed)]
    [InlineData(OrderStatus.Cancelled, StockReservationState.Released)]
    [InlineData(OrderStatus.Expired, StockReservationState.Released)]
    public void ClosingAMultiLineOrderPreservesEachSnapshotAndClosesAllHoldsTogether(
        OrderStatus target, StockReservationState expected)
    {
        var order = BuildOrder([new OrderItem(ProductId(2), 7, 0.10m), new OrderItem(ProductId(1), 3, 2.35m)]);
        var first = new StockReservation(order, BuildBalance(onHand: 3, productNumber: 1));
        var second = new StockReservation(order, BuildBalance(onHand: 7, productNumber: 2));
        var decision = target == OrderStatus.Expired ? ExpiresAt : ExpiresAt.AddMicroseconds(-1);

        Assert.True(Transition(order, target, decision, ClosingUserId, out _));
        Assert.False(Transition(order, target, ExpiresAt.AddDays(1), CreatorId, out var replay));

        Assert.Null(replay);
        Assert.Equal((3, 2.35m, 7.05m), (first.Quantity, first.Item.UnitPrice, first.Item.LineTotal));
        Assert.Equal((7, 0.10m, 0.70m), (second.Quantity, second.Item.UnitPrice, second.Item.LineTotal));
        Assert.Equal(7.75m, order.TotalAmount);
        Assert.All(new[] { first, second }, hold =>
        {
            Assert.Equal(expected, hold.State);
            Assert.Equal(decision, hold.ClosedAtUtc);
            Assert.Equal(ExpiresAt, hold.ExpiresAtUtc);
        });
    }

    [Fact]
    public void ChangingTheSourceCollectionCannotChangeTheOrderItems()
    {
        var original = new OrderItem(ProductId(1), 2, 3m);
        var replacement = new OrderItem(ProductId(2), 7, 1m);
        var cart = new List<OrderItem> { original };
        var order = BuildOrder(cart);

        cart[0] = replacement;
        cart.Add(replacement);
        Assert.Throws<NotSupportedException>(() => ((IList<OrderItem>)order.Items)[0] = replacement);
        Assert.Throws<NotSupportedException>(() => ((IList<OrderItem>)order.Items).Clear());
        Assert.True(order.Confirm(ClosingUserId, CreatedAt));

        Assert.Same(original, Assert.Single(order.Items));
        Assert.Equal(2, original.Quantity);
        Assert.Equal(6m, order.TotalAmount);
    }

    [Fact]
    public void OrdersRequireValidOwnershipAndAtLeastOneDistinctItem()
    {
        var item = new OrderItem(ProductId(1), 1, 1m);
        OrderItem[] cart = [item];

        Assert.Equal("id", Assert.Throws<ArgumentException>(() =>
            new Order(Guid.Empty, StoreId, CreatorId, CreatedAt, ExpiresAt, cart)).ParamName);
        Assert.Equal("storeId", Assert.Throws<ArgumentException>(() =>
            new Order(OrderId, Guid.Empty, CreatorId, CreatedAt, ExpiresAt, cart)).ParamName);
        Assert.Equal("createdByUserId", Assert.Throws<ArgumentException>(() =>
            new Order(OrderId, StoreId, Guid.Empty, CreatedAt, ExpiresAt, cart)).ParamName);
        Assert.Equal("items", Assert.Throws<ArgumentNullException>(() =>
            new Order(OrderId, StoreId, CreatorId, CreatedAt, ExpiresAt, null!)).ParamName);
        Assert.Equal("items", Assert.Throws<ArgumentException>(() => BuildOrder([])).ParamName);
        Assert.Equal("items", Assert.Throws<ArgumentException>(() => BuildOrder([null!])).ParamName);
        Assert.Equal("items", Assert.Throws<ArgumentException>(() =>
            BuildOrder([item, new OrderItem(item.ProductId, 2, 1m)])).ParamName);
    }

    [Fact]
    public void OrderTotalAcceptsItsMaximumAndRejectsAnAdditionalCent()
    {
        var first = new OrderItem(ProductId(1), 1_000_000, Product.MaxUnitPrice);
        var second = new OrderItem(ProductId(2), 1, 9_999.99m);
        var order = BuildOrder([first, second]);

        Assert.Equal(Order.MaxTotalAmount, order.TotalAmount);
        Assert.Equal("items", Assert.Throws<ArgumentOutOfRangeException>(() =>
            BuildOrder([first, second, new OrderItem(ProductId(3), 1, 0.01m)])).ParamName);
        Assert.Equal(0m, BuildOrder([new OrderItem(ProductId(1), 1, 0m)]).TotalAmount);
    }

    [Theory]
    [InlineData(OrderStatus.Confirmed, -1, InventoryMovementKind.Confirm)]
    [InlineData(OrderStatus.Confirmed, 0, null)]
    [InlineData(OrderStatus.Confirmed, 1, null)]
    [InlineData(OrderStatus.Cancelled, -1, InventoryMovementKind.Release)]
    [InlineData(OrderStatus.Cancelled, 0, null)]
    [InlineData(OrderStatus.Cancelled, 1, null)]
    [InlineData(OrderStatus.Expired, -1, null)]
    [InlineData(OrderStatus.Expired, 0, InventoryMovementKind.Release)]
    [InlineData(OrderStatus.Expired, 1, InventoryMovementKind.Release)]
    public void ReservedOrderTransitionObeysTheExactDeadline(OrderStatus target, int ticksFromExpiry, InventoryMovementKind? expectedMovement)
    {
        var order = BuildOrder();
        var decision = ExpiresAt.AddTicks(ticksFromExpiry);
        if (expectedMovement is null)
        {
            Assert.Throws<InvalidOperationException>(() => Transition(order, target, decision, ClosingUserId, out _));
            AssertStillReserved(order);
            return;
        }

        Assert.True(Transition(order, target, decision, ClosingUserId, out var movement));
        Assert.Equal(expectedMovement, movement);
        Assert.Equal(target, order.Status);
        Assert.Equal(decision, order.ClosedAtUtc);
        Assert.Equal(decision, order.UpdatedAtUtc);
        Assert.Equal(target == OrderStatus.Expired ? (Guid?)null : ClosingUserId, order.ClosedByUserId);
    }

    [Theory]
    [InlineData(OrderStatus.Confirmed, OrderStatus.Confirmed)]
    [InlineData(OrderStatus.Confirmed, OrderStatus.Cancelled)]
    [InlineData(OrderStatus.Confirmed, OrderStatus.Expired)]
    [InlineData(OrderStatus.Cancelled, OrderStatus.Confirmed)]
    [InlineData(OrderStatus.Cancelled, OrderStatus.Cancelled)]
    [InlineData(OrderStatus.Cancelled, OrderStatus.Expired)]
    [InlineData(OrderStatus.Expired, OrderStatus.Confirmed)]
    [InlineData(OrderStatus.Expired, OrderStatus.Cancelled)]
    [InlineData(OrderStatus.Expired, OrderStatus.Expired)]
    public void TerminalOrdersReplayTheSameActionAndRejectEveryOtherAction(OrderStatus terminalStatus, OrderStatus requestedStatus)
    {
        var order = BuildOrder();
        var decision = terminalStatus == OrderStatus.Expired ? ExpiresAt : ExpiresAt.AddSeconds(-1);
        var replayTime = ExpiresAt.AddDays(1);
        var item = Assert.Single(order.Items);

        Assert.True(Transition(order, terminalStatus, decision, ClosingUserId, out _));
        if (requestedStatus == terminalStatus)
        {
            Assert.False(Transition(order, requestedStatus, replayTime, CreatorId, out var movement));
            Assert.Null(movement);
        }
        else
        {
            var conflictingTime = requestedStatus == OrderStatus.Expired ? ExpiresAt : ExpiresAt.AddTicks(-1);
            InventoryMovementKind? movement = null;
            Assert.Throws<InvalidOperationException>(() => Transition(order, requestedStatus, conflictingTime, ClosingUserId, out movement));
            Assert.Null(movement);
        }

        Assert.Equal(terminalStatus, order.Status);
        Assert.Equal(decision, order.ClosedAtUtc);
        Assert.Equal(decision, order.UpdatedAtUtc);
        Assert.Equal(terminalStatus == OrderStatus.Expired ? (Guid?)null : ClosingUserId, order.ClosedByUserId);
        Assert.Equal(ExpiresAt, order.ExpiresAtUtc);
        Assert.Same(item, Assert.Single(order.Items));
        Assert.Equal(item.LineTotal, order.TotalAmount);
    }

    [Theory]
    [InlineData(OrderStatus.Confirmed)]
    [InlineData(OrderStatus.Cancelled)]
    public void ManualTransitionsAcceptCreationTimeAndRequireANonemptyActor(OrderStatus target)
    {
        var order = BuildOrder();
        Assert.Equal("actorUserId", Assert.Throws<ArgumentException>(() =>
            Transition(order, target, CreatedAt, Guid.Empty, out _)).ParamName);
        AssertStillReserved(order);
        Assert.True(Transition(order, target, CreatedAt, ClosingUserId, out _));
        Assert.Equal(CreatedAt, order.ClosedAtUtc);
        Assert.Equal(ClosingUserId, order.ClosedByUserId);
    }

    [Theory]
    [InlineData(OrderStatus.Confirmed)]
    [InlineData(OrderStatus.Cancelled)]
    [InlineData(OrderStatus.Expired)]
    public void AllTransitionsRequireUtcDecisionTimeAtOrAfterCreation(OrderStatus target)
    {
        var order = BuildOrder();
        foreach (var kind in new[] { DateTimeKind.Unspecified, DateTimeKind.Local })
        {
            Assert.Equal("decisionAtUtc", Assert.Throws<ArgumentException>(() =>
                Transition(order, target, DateTime.SpecifyKind(CreatedAt, kind), ClosingUserId, out _)).ParamName);
            AssertStillReserved(order);
        }

        Assert.Equal("decisionAtUtc", Assert.Throws<ArgumentOutOfRangeException>(() =>
            Transition(order, target, CreatedAt.AddTicks(-1), ClosingUserId, out _)).ParamName);
        AssertStillReserved(order);
    }

    [Theory]
    [InlineData(OrderStatus.Confirmed, StockReservationState.Consumed, 7, 5)]
    [InlineData(OrderStatus.Cancelled, StockReservationState.Released, 10, 8)]
    [InlineData(OrderStatus.Expired, StockReservationState.Released, 10, 8)]
    public void OrderTransitionProvidesTheInventoryEffectOnce(OrderStatus target, StockReservationState reservationState,
        int afterOnHand, int afterAvailable)
    {
        var item = new OrderItem(ProductId(1), 3, 1m);
        var order = BuildOrder([item]);
        var stock = BuildBalance(onHand: 10, reserved: 2);
        var reservation = new StockReservation(order, stock);
        stock.ApplyMovement(ReserveMovementId, InventoryMovementKind.Reserve, reservation.Quantity, null, CorrelationId, CreatedAt,
            actorUserId: CreatorId, orderId: order.Id, eventId: ReserveEventId);
        Assert.Equal((10, 5, 5), (stock.OnHand, stock.Reserved, stock.Available));
        Assert.Equal(StockReservationState.Active, reservation.State);

        var decision = target == OrderStatus.Expired ? ExpiresAt : ExpiresAt.AddTicks(-1);
        Assert.True(Transition(order, target, decision, ClosingUserId, out var movementKind));
        var movement = stock.ApplyMovement(ClosingMovementId, Assert.IsType<InventoryMovementKind>(movementKind), reservation.Quantity,
            null, ClosingCorrelationId, decision, actorUserId: order.ClosedByUserId,
            workerName: target == OrderStatus.Expired ? "reservation-expiry" : null, orderId: order.Id, eventId: ClosingEventId);

        Assert.Equal((afterOnHand, 2, afterAvailable), (stock.OnHand, stock.Reserved, stock.Available));
        Assert.Equal((afterOnHand - 10, -3), (movement.OnHandDelta, movement.ReservedDelta));
        Assert.Equal((reservationState, decision), (reservation.State, reservation.ClosedAtUtc));
        Assert.Throws<InvalidOperationException>(() => new StockReservation(order, stock));
        Assert.False(Transition(order, target, ExpiresAt.AddMinutes(1), ClosingUserId, out var replayMovement));
        Assert.Null(replayMovement);
    }

    [Fact]
    public void CreationRequiresUtcTimestampsAndAnExpiryAfterCreation()
    {
        var order = BuildOrder();
        var nonUtcCreation = DateTime.SpecifyKind(CreatedAt, DateTimeKind.Unspecified);
        var nonUtcExpiry = DateTime.SpecifyKind(ExpiresAt, DateTimeKind.Local);

        Assert.Equal("createdAtUtc", Assert.Throws<ArgumentException>(() =>
            new Order(OrderId, StoreId, CreatorId, nonUtcCreation, ExpiresAt, order.Items)).ParamName);
        Assert.Equal("expiresAtUtc", Assert.Throws<ArgumentException>(() =>
            new Order(OrderId, StoreId, CreatorId, CreatedAt, nonUtcExpiry, order.Items)).ParamName);
        Assert.Equal("expiresAtUtc", Assert.Throws<ArgumentOutOfRangeException>(() =>
            new Order(OrderId, StoreId, CreatorId, CreatedAt, CreatedAt, order.Items)).ParamName);
        Assert.Equal("expiresAtUtc", Assert.Throws<ArgumentOutOfRangeException>(() =>
            new Order(OrderId, StoreId, CreatorId, CreatedAt, CreatedAt.AddTicks(-1), order.Items)).ParamName);
    }

    private static void AssertStillReserved(Order order)
    {
        Assert.Equal(OrderStatus.Reserved, order.Status);
        Assert.Equal(CreatedAt, order.UpdatedAtUtc);
        Assert.Equal(ExpiresAt, order.ExpiresAtUtc);
        Assert.Null(order.ClosedAtUtc);
        Assert.Null(order.ClosedByUserId);
    }

    private static bool Transition(Order order, OrderStatus targetStatus, DateTime decisionAt, Guid actorId,
        out InventoryMovementKind? movementKind) => targetStatus switch
        {
            OrderStatus.Confirmed => order.Confirm(actorId, decisionAt, out movementKind),
            OrderStatus.Cancelled => order.Cancel(actorId, decisionAt, out movementKind),
            OrderStatus.Expired => order.Expire(decisionAt, out movementKind),
            _ => throw new ArgumentOutOfRangeException(nameof(targetStatus))
        };
}
