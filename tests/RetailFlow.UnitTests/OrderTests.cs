using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using Xunit;

namespace RetailFlow.UnitTests;

public sealed class OrderTests
{
    private static readonly DateTime CreatedAt = new(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime ExpiresAt = CreatedAt.AddMinutes(15);
    private static readonly Guid StoreId = Guid.NewGuid();
    private static readonly Guid CreatorId = Guid.NewGuid();
    private static readonly Guid ClosingUserId = Guid.NewGuid();

    [Fact]
    public void NewOrderStartsReservedAndCalculatesExactUsdTotalsFromItsSnapshots()
    {
        var id = Guid.NewGuid();
        var product = new Product(Guid.NewGuid(), "RF-001", "Bottle", null, 19.99m, CreatedAt);
        var order = new Order(id, StoreId, CreatorId, CreatedAt, ExpiresAt,
            [new OrderItem(product.Id, 3, product.UnitPrice), new OrderItem(Guid.NewGuid(), 2, 0.05m)]);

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
    public void ChangingTheSourceCollectionCannotChangeTheOrderItems()
    {
        var original = new OrderItem(Guid.NewGuid(), 2, 3m);
        var replacement = new OrderItem(Guid.NewGuid(), 7, 1m);
        var cart = new List<OrderItem> { original };
        var order = CreateOrder(cart);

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
        var item = new OrderItem(Guid.NewGuid(), 1, 1m);
        OrderItem[] cart = [item];

        Assert.Equal("id", Assert.Throws<ArgumentException>(() =>
            new Order(Guid.Empty, StoreId, CreatorId, CreatedAt, ExpiresAt, cart)).ParamName);
        Assert.Equal("storeId", Assert.Throws<ArgumentException>(() =>
            new Order(Guid.NewGuid(), Guid.Empty, CreatorId, CreatedAt, ExpiresAt, cart)).ParamName);
        Assert.Equal("createdByUserId", Assert.Throws<ArgumentException>(() =>
            new Order(Guid.NewGuid(), StoreId, Guid.Empty, CreatedAt, ExpiresAt, cart)).ParamName);
        Assert.Equal("items", Assert.Throws<ArgumentNullException>(() =>
            new Order(Guid.NewGuid(), StoreId, CreatorId, CreatedAt, ExpiresAt, null!)).ParamName);
        Assert.Equal("items", Assert.Throws<ArgumentException>(() => CreateOrder([])).ParamName);
        Assert.Equal("items", Assert.Throws<ArgumentException>(() => CreateOrder([null!])).ParamName);
        Assert.Equal("items", Assert.Throws<ArgumentException>(() =>
            CreateOrder([item, new OrderItem(item.ProductId, 2, 1m)])).ParamName);
    }

    [Fact]
    public void OrderTotalAcceptsItsMaximumAndRejectsAnAdditionalCent()
    {
        var first = new OrderItem(Guid.NewGuid(), 1_000_000, Product.MaxUnitPrice);
        var second = new OrderItem(Guid.NewGuid(), 1, 9_999.99m);
        var order = CreateOrder([first, second]);

        Assert.Equal(Order.MaxTotalAmount, order.TotalAmount);
        Assert.Equal("items", Assert.Throws<ArgumentOutOfRangeException>(() =>
            CreateOrder([first, second, new OrderItem(Guid.NewGuid(), 1, 0.01m)])).ParamName);
        Assert.Equal(0m, CreateOrder([new OrderItem(Guid.NewGuid(), 1, 0m)]).TotalAmount);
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
        var order = CreateOrder();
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
        var order = CreateOrder();
        var decision = terminalStatus == OrderStatus.Expired ? ExpiresAt : ExpiresAt.AddSeconds(-1);
        var replayTime = ExpiresAt.AddDays(1);
        var item = Assert.Single(order.Items);

        Assert.True(Transition(order, terminalStatus, decision, ClosingUserId, out _));
        if (requestedStatus == terminalStatus)
        {
            Assert.False(Transition(order, requestedStatus, replayTime, Guid.NewGuid(), out var movement));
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
        var order = CreateOrder();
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
        var order = CreateOrder();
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
        var item = new OrderItem(Guid.NewGuid(), 3, 1m);
        var order = CreateOrder([item]);
        var stock = new InventoryBalance(StoreId, item.ProductId, CreatedAt, onHand: 10, reserved: 2);
        var reservation = new StockReservation(order, stock);
        stock.ApplyMovement(Guid.NewGuid(), InventoryMovementKind.Reserve, reservation.Quantity, null, Guid.NewGuid(), CreatedAt,
            actorUserId: CreatorId, orderId: order.Id, eventId: Guid.NewGuid());
        Assert.Equal((10, 5, 5), (stock.OnHand, stock.Reserved, stock.Available));
        Assert.Equal(StockReservationState.Active, reservation.State);

        var decision = target == OrderStatus.Expired ? ExpiresAt : ExpiresAt.AddTicks(-1);
        Assert.True(Transition(order, target, decision, ClosingUserId, out var movementKind));
        var movement = stock.ApplyMovement(Guid.NewGuid(), Assert.IsType<InventoryMovementKind>(movementKind), reservation.Quantity,
            null, Guid.NewGuid(), decision, actorUserId: order.ClosedByUserId,
            workerName: target == OrderStatus.Expired ? "reservation-expiry" : null, orderId: order.Id, eventId: Guid.NewGuid());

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
        var order = CreateOrder();
        var nonUtcCreation = DateTime.SpecifyKind(CreatedAt, DateTimeKind.Unspecified);
        var nonUtcExpiry = DateTime.SpecifyKind(ExpiresAt, DateTimeKind.Local);

        Assert.Equal("createdAtUtc", Assert.Throws<ArgumentException>(() =>
            new Order(Guid.NewGuid(), StoreId, CreatorId, nonUtcCreation, ExpiresAt, order.Items)).ParamName);
        Assert.Equal("expiresAtUtc", Assert.Throws<ArgumentException>(() =>
            new Order(Guid.NewGuid(), StoreId, CreatorId, CreatedAt, nonUtcExpiry, order.Items)).ParamName);
        Assert.Equal("expiresAtUtc", Assert.Throws<ArgumentOutOfRangeException>(() =>
            new Order(Guid.NewGuid(), StoreId, CreatorId, CreatedAt, CreatedAt, order.Items)).ParamName);
        Assert.Equal("expiresAtUtc", Assert.Throws<ArgumentOutOfRangeException>(() =>
            new Order(Guid.NewGuid(), StoreId, CreatorId, CreatedAt, CreatedAt.AddTicks(-1), order.Items)).ParamName);
    }

    private static void AssertStillReserved(Order order)
    {
        Assert.Equal(OrderStatus.Reserved, order.Status);
        Assert.Equal(CreatedAt, order.UpdatedAtUtc);
        Assert.Equal(ExpiresAt, order.ExpiresAtUtc);
        Assert.Null(order.ClosedAtUtc);
        Assert.Null(order.ClosedByUserId);
    }

    private static Order CreateOrder(IEnumerable<OrderItem>? items = null) =>
        new(Guid.NewGuid(), StoreId, CreatorId, CreatedAt, ExpiresAt,
            items ?? [new OrderItem(Guid.NewGuid(), 1, 10m)]);

    private static bool Transition(Order order, OrderStatus targetStatus, DateTime decisionAt, Guid actorId,
        out InventoryMovementKind? movementKind) => targetStatus switch
        {
            OrderStatus.Confirmed => order.Confirm(actorId, decisionAt, out movementKind),
            OrderStatus.Cancelled => order.Cancel(actorId, decisionAt, out movementKind),
            OrderStatus.Expired => order.Expire(decisionAt, out movementKind),
            _ => throw new ArgumentOutOfRangeException(nameof(targetStatus))
        };
}
