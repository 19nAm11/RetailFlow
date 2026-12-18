using Microsoft.EntityFrameworkCore;
using Npgsql;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Infrastructure.Persistence.Entities;
using Xunit;

namespace RetailFlow.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
[Trait("Category", "PostgreSql")]
public sealed class StockReservationPersistenceTests(PostgreSqlTestDatabase database)
{
    private static readonly DateTime CreatedAt = new(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime ExpiresAt = CreatedAt.AddMinutes(15);
    private static readonly DateTime ClosedAt = CreatedAt.AddMinutes(1);

    [Theory]
    [InlineData(OrderStatus.Confirmed, StockReservationState.Consumed, 7)]
    [InlineData(OrderStatus.Cancelled, StockReservationState.Released, 10)]
    [InlineData(OrderStatus.Expired, StockReservationState.Released, 10)]
    public Task ReservationFollowsTheCommittedOrderTransition(
        OrderStatus status, StockReservationState expectedState, int expectedOnHand) =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using (var setup = new RetailFlowDbContext(options))
            {
                await SeedAsync(setup, cancellationToken);
            }

            await using var db = new RetailFlowDbContext(options);
            var reservation = await db.StockReservations.SingleAsync(cancellationToken);
            var balance = await db.Inventory.SingleAsync(cancellationToken);
            var order = reservation.Order;
            var decision = status == OrderStatus.Expired ? ExpiresAt : ClosedAt;
            Assert.Equal(OrderStatus.Reserved, order.Status);
            Assert.Equal(StockReservationState.Active, reservation.State);
            Assert.Equal(3, reservation.Quantity);
            Assert.Equal(3, balance.Reserved);
            Assert.Equal(CreatedAt, reservation.ReservedAtUtc);
            Assert.Equal(ExpiresAt, reservation.ExpiresAtUtc);
            Assert.Same(reservation.Item, Assert.Single(order.Items));

            Assert.True(CloseOrder(order, status, decision, out var movementKind));
            var kind = Assert.IsType<InventoryMovementKind>(movementKind);
            var workerName = status == OrderStatus.Expired ? "reservation-expiry" : null;
            balance.ApplyMovement(Guid.NewGuid(), kind, reservation.Quantity, null, Guid.NewGuid(), decision,
                order.ClosedByUserId, workerName);
            await db.SaveChangesAsync(cancellationToken);

            await using var verification = new RetailFlowDbContext(options);
            var stored = await verification.StockReservations.SingleAsync(cancellationToken);
            var savedBalance = await verification.Inventory.SingleAsync(cancellationToken);
            Assert.Equal(expectedState, stored.State);
            Assert.Equal(3, stored.Quantity);
            Assert.Equal(decision, stored.ClosedAtUtc);
            Assert.Equal(expectedOnHand, savedBalance.OnHand);
            Assert.Equal(0, savedBalance.Reserved);
            Assert.False(CloseOrder(stored.Order, status, ExpiresAt.AddMinutes(1), out var replayMovement));
            Assert.Null(replayMovement);
            Assert.Equal(0, await verification.SaveChangesAsync(cancellationToken));
            Assert.Equal(1, await verification.InventoryMovements.CountAsync(cancellationToken));
        });

    [Fact]
    public Task OrderTotalAndItemPriceRoundTripExactlyWhenCatalogPriceChanges() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using (var db = new RetailFlowDbContext(options))
            {
                await SeedAsync(db, cancellationToken, unitPrice: Product.MaxUnitPrice);
                var product = await db.Products.SingleAsync(cancellationToken);
                Assert.Equal(9_999_999_999.99m, product.UnitPrice);
                product.SetUnitPrice(0.01m, ClosedAt);
                await db.SaveChangesAsync(cancellationToken);
            }

            await using var verification = new RetailFlowDbContext(options);
            var reservation = await verification.StockReservations.SingleAsync(cancellationToken);
            var item = Assert.Single(reservation.Order.Items);
            var savedProduct = await verification.Products.SingleAsync(cancellationToken);
            var savedBalance = await verification.Inventory.SingleAsync(cancellationToken);

            Assert.Equal(0.01m, savedProduct.UnitPrice);
            Assert.Equal(savedProduct.Id, item.ProductId);
            Assert.Equal((savedBalance.StoreId, savedBalance.ProductId), (reservation.Order.StoreId, item.ProductId));
            Assert.Same(item, reservation.Item);
            Assert.Equal(9_999_999_999.99m, item.UnitPrice);
            Assert.Equal(29_999_999_999.97m, reservation.Order.TotalAmount);
        });

    [Fact]
    public Task PostgreSqlRejectsSubCentOrderAmountsWithoutRounding() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var (order, balance) = await SeedAsync(db, cancellationToken);
            var alternate = await AddAlternativeInventoryAsync(db, balance, false, cancellationToken);

            var orderFailure = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO retailflow.orders (id, store_id, created_by_user_id, status, total_amount, currency, created_at, expires_at)
                VALUES ({Guid.NewGuid()}, {order.StoreId}, {order.CreatedByUserId}, 'pending', 1.001, 'USD', {CreatedAt}, {ExpiresAt});
                """, cancellationToken));
            var itemFailure = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO retailflow.order_items (order_id, store_id, product_id, quantity, unit_price)
                VALUES ({order.Id}, {alternate.StoreId}, {alternate.ProductId}, 1, 1.001);
                """, cancellationToken));

            Assert.Equal(PostgresErrorCodes.CheckViolation, orderFailure.SqlState);
            Assert.Equal("ck_orders_total", orderFailure.ConstraintName);
            Assert.Equal(PostgresErrorCodes.CheckViolation, itemFailure.SqlState);
            Assert.Equal("ck_order_items_unit_price", itemFailure.ConstraintName);
        });

    [Fact]
    public Task AStaleCancellationCannotCommitASecondRelease() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var (order, balance) = await SeedAsync(db, cancellationToken);
            await using var staleDb = new RetailFlowDbContext(options);
            var stale = await staleDb.StockReservations.SingleAsync(cancellationToken);

            Assert.True(order.Cancel(order.CreatedByUserId, ClosedAt));
            balance.ApplyMovement(Guid.NewGuid(), InventoryMovementKind.Release, 3, null, Guid.NewGuid(), ClosedAt,
                order.CreatedByUserId);
            await db.SaveChangesAsync(cancellationToken);

            Assert.True(stale.Order.Cancel(order.CreatedByUserId, ClosedAt.AddSeconds(1)));
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => staleDb.SaveChangesAsync(cancellationToken));

            await using var verification = new RetailFlowDbContext(options);
            var saved = await verification.StockReservations.SingleAsync(cancellationToken);
            Assert.Equal(ClosedAt, saved.ClosedAtUtc);
            Assert.Equal(StockReservationState.Released, saved.State);
            Assert.Equal(1, await verification.InventoryMovements.CountAsync(cancellationToken));
        });

    [Fact]
    public Task PostgreSqlRejectsDuplicateReservationsAndTerminalOrdersCannotReopen() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var (order, balance) = await SeedAsync(db, cancellationToken);
            var duplicate = await Assert.ThrowsAsync<PostgresException>(() => InsertReservationAsync(db, order.Id,
                balance.StoreId, balance.ProductId, cancellationToken));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);
            Assert.Equal("pk_stock_reservations", duplicate.ConstraintName);

            Assert.True(order.Cancel(order.CreatedByUserId, ClosedAt));
            await db.SaveChangesAsync(cancellationToken);
            var reopen = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE retailflow.orders SET status = 'pending', closed_at = NULL, closed_by_user_id = NULL WHERE id = {order.Id};
                """, cancellationToken));
            Assert.Equal(PostgresErrorCodes.CheckViolation, reopen.SqlState);
        });

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public Task PostgreSqlRejectsAnOrderLineWithNonpositiveQuantity(int quantity) =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var (order, balance) = await SeedAsync(db, cancellationToken);
            var alternate = await AddAlternativeInventoryAsync(db, balance, false, cancellationToken);
            var failure = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO retailflow.order_items (order_id, store_id, product_id, quantity, unit_price)
                VALUES ({order.Id}, {alternate.StoreId}, {alternate.ProductId}, {quantity}, 1);
                """, cancellationToken));

            Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
            Assert.Equal("ck_order_items_quantity", failure.ConstraintName);
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task PostgreSqlRejectsReservationsForInventoryOutsideTheOrderLine(bool useOtherStore) =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var (order, balance) = await SeedAsync(db, cancellationToken, addReservation: false);
            var alternate = await AddAlternativeInventoryAsync(db, balance, useOtherStore, cancellationToken);
            var failure = await Assert.ThrowsAsync<PostgresException>(() => InsertReservationAsync(db, order.Id,
                alternate.StoreId, alternate.ProductId, cancellationToken));

            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, failure.SqlState);
            Assert.Empty(await db.StockReservations.ToListAsync(cancellationToken));
        });

    [Fact]
    public Task PostgreSqlRejectsAddingAReservationAfterTheOrderHasClosed() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var (order, balance) = await SeedAsync(db, cancellationToken, addReservation: false);
            Assert.True(order.Cancel(order.CreatedByUserId, ClosedAt));
            await db.SaveChangesAsync(cancellationToken);

            var failure = await Assert.ThrowsAsync<PostgresException>(() => InsertReservationAsync(db, order.Id,
                balance.StoreId, balance.ProductId, cancellationToken));
            Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
        });

    [Fact]
    public Task PostgreSqlPreservesReservedQuantityAndReservationHistory() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var (order, balance) = await SeedAsync(db, cancellationToken);
            var update = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE retailflow.order_items SET quantity = 4 WHERE order_id = {order.Id} AND product_id = {balance.ProductId};
                """, cancellationToken));
            var delete = await Assert.ThrowsAsync<PostgresException>(() => db.StockReservations.ExecuteDeleteAsync(cancellationToken));

            Assert.Equal(PostgresErrorCodes.CheckViolation, update.SqlState);
            Assert.Equal(PostgresErrorCodes.CheckViolation, delete.SqlState);
            Assert.Equal(3, (await db.StockReservations.AsNoTracking().SingleAsync(cancellationToken)).Quantity);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CommittedOrdersRejectAdditionalItems(bool closed) => database.RunAsync(async (options, ct) =>
    {
        await using var db = new RetailFlowDbContext(options);
        var (order, balance) = await SeedAsync(db, ct);
        var alternate = await AddAlternativeInventoryAsync(db, balance, false, ct);
        if (closed)
        {
            Assert.True(order.Cancel(order.CreatedByUserId, ClosedAt));
            balance.ApplyMovement(Guid.NewGuid(), InventoryMovementKind.Release, 3, null, Guid.NewGuid(), ClosedAt, order.CreatedByUserId);
            await db.SaveChangesAsync(ct);
        }

        var failure = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO retailflow.order_items (order_id, store_id, product_id, quantity, unit_price)
            VALUES ({order.Id}, {order.StoreId}, {alternate.ProductId}, 1, 2.00);
            """, ct));
        Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
        Assert.Equal("ck_order_children_creation_transaction", failure.ConstraintName);
        var saved = await db.Orders.AsNoTracking().SingleAsync(ct);
        Assert.Equal(Assert.Single(saved.Items).LineTotal, saved.TotalAmount);
        Assert.Equal(1, await db.StockReservations.CountAsync(ct));
    });

    [Fact]
    public Task CommittedPendingOrdersRejectLateReservationLinks() => database.RunAsync(async (options, ct) =>
    {
        await using var db = new RetailFlowDbContext(options);
        var (order, balance) = await SeedAsync(db, ct, addReservation: false);

        var failure = await Assert.ThrowsAsync<PostgresException>(() => InsertReservationAsync(db, order.Id, order.StoreId, balance.ProductId, ct));
        Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
        Assert.Equal("ck_order_children_creation_transaction", failure.ConstraintName);
        Assert.Empty(await db.StockReservations.ToListAsync(ct));
        Assert.Equal(0, (await db.Inventory.AsNoTracking().SingleAsync(ct)).Reserved);
    });

    private static async Task<(Order Order, InventoryBalance Balance)> SeedAsync(
        RetailFlowDbContext db, CancellationToken cancellationToken, bool addReservation = true, decimal unitPrice = 1m)
    {
        await db.Database.MigrateAsync(cancellationToken);
        var store = new Store(Guid.NewGuid(), "STORE-01", "Store", "Tampa", "FL", "US", CreatedAt);
        var product = new Product(Guid.NewGuid(), "SKU-01", "Product", null, unitPrice, CreatedAt);
        var user = new UserAccount
        {
            Id = Guid.NewGuid(),
            IdentityIssuer = "https://identity.invalid",
            IdentitySubject = "reservation-test",
            CreatedAt = CreatedAt
        };
        var balance = new InventoryBalance(store.Id, product.Id, CreatedAt, onHand: 10, reserved: addReservation ? 3 : 0);
        var order = new Order(Guid.NewGuid(), store.Id, user.Id, CreatedAt, ExpiresAt, [new OrderItem(product.Id, 3, product.UnitPrice)]);
        db.AddRange(store, product, user, balance, order);
        if (addReservation)
        {
            db.StockReservations.Add(new StockReservation(order, balance));
        }

        await db.SaveChangesAsync(cancellationToken);
        return (order, balance);
    }

    private static async Task<InventoryBalance> AddAlternativeInventoryAsync(
        RetailFlowDbContext db, InventoryBalance balance, bool useOtherStore, CancellationToken cancellationToken)
    {
        var storeId = balance.StoreId;
        var productId = balance.ProductId;
        if (useOtherStore)
        {
            var store = new Store(Guid.NewGuid(), "STORE-02", "Other store", "Tampa", "FL", "US", CreatedAt);
            db.Stores.Add(store);
            storeId = store.Id;
        }
        else
        {
            var product = new Product(Guid.NewGuid(), "SKU-02", "Other product", null, 1m, CreatedAt);
            db.Products.Add(product);
            productId = product.Id;
        }

        var alternative = new InventoryBalance(storeId, productId, CreatedAt, onHand: 10);
        db.Inventory.Add(alternative);
        await db.SaveChangesAsync(cancellationToken);
        return alternative;
    }

    private static Task<int> InsertReservationAsync(RetailFlowDbContext db, Guid orderId, Guid storeId, Guid productId,
        CancellationToken cancellationToken) => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO retailflow.stock_reservations (order_id, store_id, product_id) VALUES ({orderId}, {storeId}, {productId});
            """, cancellationToken);

    private static bool CloseOrder(Order order, OrderStatus status, DateTime decision, out InventoryMovementKind? movementKind) => status switch
    {
        OrderStatus.Confirmed => order.Confirm(order.CreatedByUserId, decision, out movementKind),
        OrderStatus.Cancelled => order.Cancel(order.CreatedByUserId, decision, out movementKind),
        OrderStatus.Expired => order.Expire(decision, out movementKind),
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };
}
