using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Infrastructure.Persistence.Entities;
using Xunit;

namespace RetailFlow.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
[Trait("Category", "PostgreSql")]
public sealed class OrderCreationPersistenceTests(PostgreSqlTestDatabase database)
{
    private static readonly DateTime SeededAt = new(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
    private static readonly Guid FirstProduct = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid SecondProduct = Guid.Parse("00000000-0000-0000-0000-000000000002");
    private static readonly Guid ThirdProduct = Guid.Parse("00000000-0000-0000-0000-000000000003");
    private static readonly (Guid ProductId, int Quantity)[] Cart = [(ThirdProduct, 3), (FirstProduct, 2), (SecondProduct, 4)];
    private const string Key = "multi-item";
    private const int LifetimeMinutes = 25;

    [Fact]
    public Task MultiItemOrderCommitsStockAndEveryRelatedRecordOnce() =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var (actorId, storeId) = await SeedAsync(db, ct);
            var service = CreateService(options);
            var correlationId = Guid.NewGuid();

            var original = await service.CreateAsync(actorId, storeId, Key, Cart, correlationId, ct);
            var replay = await service.CreateAsync(actorId, storeId, Key, Cart.Reverse(), Guid.NewGuid(), ct);
            var conflict = await service.CreateAsync(actorId, storeId, Key,
                [(FirstProduct, 1), (SecondProduct, 4), (ThirdProduct, 3)], Guid.NewGuid(), ct);

            Assert.Equal(IdempotencyOutcome.Executed, original.Outcome);
            Assert.Equal(IdempotencyOutcome.Replayed, replay.Outcome);
            Assert.Equal(original.Response, replay.Response);
            Assert.Equal(IdempotencyOutcome.Conflict, conflict.Outcome);
            Assert.Null(conflict.Response);
            var order = await db.Orders.AsNoTracking().SingleAsync(ct);
            Assert.Equal(new IdempotencyResponse(201, OrderId: order.Id), original.Response);
            Assert.Equal((actorId, storeId, OrderStatus.Reserved, 23m, "USD"),
                (order.CreatedByUserId, order.StoreId, order.Status, order.TotalAmount, order.Currency));
            Assert.Equal(order.CreatedAtUtc.AddMinutes(LifetimeMinutes), order.ExpiresAtUtc);
            Assert.Equal(new[] { (FirstProduct, 2, 1m), (SecondProduct, 4, 3m), (ThirdProduct, 3, 3m) },
                order.Items.OrderBy(item => item.ProductId).Select(item => (item.ProductId, item.Quantity, item.UnitPrice)));

            var reservations = await db.StockReservations.AsNoTracking().OrderBy(row => row.ProductId).ToListAsync(ct);
            var movements = await db.InventoryMovements.AsNoTracking().OrderBy(row => row.ProductId).ToListAsync(ct);
            var message = await db.OutboxEvents.AsNoTracking().SingleAsync(ct);
            var balances = await db.Inventory.AsNoTracking().OrderBy(row => row.ProductId).ToListAsync(ct);
            var binding = await db.IdempotencyRecords.AsNoTracking().SingleAsync(ct);
            Assert.Equal((order.Id, order.Id, storeId, OrderReserved.EventType),
                (message.OrderId, message.AggregateId, message.StoreId, message.EventType));
            Assert.Equal((order.Id, "completed", Key), (binding.OrderId, binding.Status, binding.IdempotencyKey));
            Assert.Equal(order.CreatedAtUtc, message.CreatedAtUtc);
            Assert.Equal(3, reservations.Count);
            Assert.Equal(3, movements.Count);
            Assert.Equal(3, balances.Count);
            foreach (var (item, index) in order.Items.OrderBy(item => item.ProductId).Select((item, index) => (item, index)))
            {
                var reservation = reservations[index];
                var movement = movements[index];
                var balance = balances[index];
                Assert.Equal((order.Id, storeId, item.ProductId, item.Quantity, StockReservationState.Active),
                    (reservation.OrderId, reservation.StoreId, reservation.ProductId, reservation.Quantity, reservation.State));
                Assert.Equal((order.CreatedAtUtc, order.ExpiresAtUtc), (reservation.ReservedAtUtc, reservation.ExpiresAtUtc));
                Assert.Equal((order.Id, message.EventId, actorId, correlationId, item.ProductId, InventoryMovementKind.Reserve),
                    (movement.OrderId, movement.EventId, movement.ActorUserId, movement.CorrelationId, movement.ProductId, movement.Kind));
                Assert.Equal((10, 1, 10, 1 + item.Quantity),
                    (movement.OnHandBefore, movement.ReservedBefore, movement.OnHandAfter, movement.ReservedAfter));
                Assert.Equal((item.ProductId, 10, 1 + item.Quantity), (balance.ProductId, balance.OnHand, balance.Reserved));
                Assert.True(order.CreatedAtUtc >= balance.UpdatedAtUtc);
            }
        });

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public Task AnUnavailableLineRollsBackEveryEarlierUpdateAndReleasesTheKey(int failedIndex, bool missingBalance) =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var failedProduct = Cart.OrderBy(line => line.ProductId).ElementAt(failedIndex).ProductId;
            var (actorId, storeId) = await SeedAsync(db, ct, failedProduct, missingBalance);
            var baseline = await ReadBalancesAsync(db, ct);
            var probe = new InventoryWriteProbe("UPDATE retailflow.inventory", expectedAttempts: 1);
            var probedOptions = new DbContextOptionsBuilder<RetailFlowDbContext>(options).AddInterceptors(probe).Options;
            var service = CreateService(probedOptions);

            var failure = await Assert.ThrowsAsync<OrderStockUnavailableException>(() =>
                service.CreateAsync(actorId, storeId, Key, Cart, Guid.NewGuid(), ct));

            Assert.Equal(failedProduct, failure.ProductId);
            Assert.Equal(failedIndex + 1, probe.Attempts);
            await AssertNoOrderEffectsAsync(db, baseline, ct);

            if (missingBalance)
            {
                db.Inventory.Add(new InventoryBalance(storeId, failedProduct, SeededAt, onHand: 10, reserved: 1));
                await db.SaveChangesAsync(ct);
            }
            else
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE retailflow.inventory SET on_hand = 10 WHERE store_id = {storeId} AND product_id = {failedProduct}
                    """, ct);
            }

            var retry = await service.CreateAsync(actorId, storeId, Key, Cart, Guid.NewGuid(), ct);
            Assert.Equal(IdempotencyOutcome.Executed, retry.Outcome);
            Assert.Equal(3, await db.StockReservations.CountAsync(ct));
            Assert.Single(await db.IdempotencyRecords.AsNoTracking().ToListAsync(ct));
        });

    [Fact]
    public Task ADatabaseFailureAfterSavingTheOrderStillRollsBackAllEffects() =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var (actorId, storeId) = await SeedAsync(db, ct);
            var baseline = await ReadBalancesAsync(db, ct);
            await db.Database.ExecuteSqlRawAsync("""
                CREATE FUNCTION retailflow.reject_test_order_completion() RETURNS trigger
                LANGUAGE plpgsql AS $reject$
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM retailflow.orders WHERE id = NEW.order_id)
                        OR (SELECT count(*) FROM retailflow.order_items WHERE order_id = NEW.order_id) <> 3
                        OR (SELECT count(*) FROM retailflow.stock_reservations WHERE order_id = NEW.order_id) <> 3
                        OR (SELECT count(*) FROM retailflow.inventory_movements WHERE order_id = NEW.order_id) <> 3
                        OR (SELECT count(*) FROM retailflow.outbox_events WHERE order_id = NEW.order_id) <> 1
                        OR (SELECT sum(reserved) FROM retailflow.inventory WHERE store_id = NEW.store_id) <> 12 THEN
                        RAISE EXCEPTION 'Expected all order effects to be staged before rejecting completion';
                    END IF;
                    RAISE EXCEPTION 'Injected order completion failure'
                        USING ERRCODE = '23514', CONSTRAINT = 'ck_test_order_completion';
                END;
                $reject$;
                CREATE TRIGGER tr_reject_test_order_completion
                    BEFORE UPDATE ON retailflow.idempotency_records
                    FOR EACH ROW EXECUTE FUNCTION retailflow.reject_test_order_completion();
                """, ct);

            var error = await Assert.ThrowsAsync<PostgresException>(() =>
                CreateService(options).CreateAsync(actorId, storeId, Key, Cart, Guid.NewGuid(), ct));

            Assert.Equal("ck_test_order_completion", error.ConstraintName);
            await AssertNoOrderEffectsAsync(db, baseline, ct);
        });

    [Fact]
    public Task OverlappingCartsWithOppositeInputOrderHaveOneWinnerWithoutPartialReservations() =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var (actorId, storeId) = await SeedAsync(db, ct);
            var probe = new InventoryWriteProbe("UPDATE retailflow.inventory", expectedAttempts: 2);
            var concurrentOptions = new DbContextOptionsBuilder<RetailFlowDbContext>(options).AddInterceptors(probe).Options;
            var service = CreateService(concurrentOptions);
            (Guid ProductId, int Quantity)[] lines = [(FirstProduct, 9), (SecondProduct, 9)];

            var attempts = await Task.WhenAll(TryCreateAsync("forward", lines), TryCreateAsync("reverse", lines.Reverse()));

            Assert.Equal(3, probe.Attempts);
            Assert.Single(attempts, attempt => attempt is null);
            Assert.Equal(FirstProduct, Assert.IsType<OrderStockUnavailableException>(Assert.Single(attempts, attempt => attempt is not null)).ProductId);
            var order = await db.Orders.AsNoTracking().SingleAsync(ct);
            Assert.Equal(2, order.Items.Count);
            Assert.Equal(2, await db.StockReservations.CountAsync(ct));
            Assert.Equal(2, await db.InventoryMovements.CountAsync(ct));
            Assert.Equal(1, await db.OutboxEvents.CountAsync(ct));
            Assert.Equal(1, await db.IdempotencyRecords.CountAsync(ct));
            var balances = await ReadBalancesAsync(db, ct);
            Assert.Equal(new[] { 10, 10, 1 }, balances.Select(row => row.Reserved));

            async Task<OrderStockUnavailableException?> TryCreateAsync(string key, IEnumerable<(Guid ProductId, int Quantity)> cart)
            {
                try
                {
                    var result = await service.CreateAsync(actorId, storeId, key, cart, Guid.NewGuid(), ct);
                    Assert.Equal(IdempotencyOutcome.Executed, result.Outcome);
                    return null;
                }
                catch (OrderStockUnavailableException failure)
                {
                    return failure;
                }
            }
        });

    [Fact]
    public Task ChangingReservationLifetimeAffectsOnlyNewOrdersAndNeverExtendsAReplay() =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var (actorId, storeId) = await SeedAsync(db, ct);
            var defaults = new PostgresOrderCreation(new IdempotencyExecutor(options), Options.Create(new OperationalOptions()));
            var first = await defaults.CreateAsync(actorId, storeId, Key, Cart, Guid.NewGuid(), ct);
            Assert.Equal(IdempotencyOutcome.Executed, first.Outcome);
            var original = await db.Orders.AsNoTracking().SingleAsync(ct);
            Assert.Equal(original.CreatedAtUtc.AddMinutes(15), original.ExpiresAtUtc);

            var changed = CreateService(options);
            var replay = await changed.CreateAsync(actorId, storeId, Key, Cart.Reverse(), Guid.NewGuid(), ct);
            var second = await changed.CreateAsync(actorId, storeId, "next-cart", Cart, Guid.NewGuid(), ct);

            Assert.Equal(IdempotencyOutcome.Replayed, replay.Outcome);
            Assert.Equal(first.Response, replay.Response);
            Assert.Equal(IdempotencyOutcome.Executed, second.Outcome);
            var stored = await db.Orders.AsNoTracking().ToListAsync(ct);
            Assert.Equal(2, stored.Count);
            Assert.Equal(original.ExpiresAtUtc, Assert.Single(stored, o => o.Id == original.Id).ExpiresAtUtc);
            var next = Assert.Single(stored, o => o.Id != original.Id);
            Assert.Equal(next.CreatedAtUtc.AddMinutes(LifetimeMinutes), next.ExpiresAtUtc);
            var reservations = await db.StockReservations.AsNoTracking().ToListAsync(ct);
            Assert.Equal(Cart.Length, reservations.Count(r => r.OrderId == original.Id));
            Assert.Equal(Cart.Length, reservations.Count(r => r.OrderId == next.Id));
            Assert.All(reservations, r => Assert.Equal(
                r.OrderId == original.Id ? original.ExpiresAtUtc : next.ExpiresAtUtc, r.ExpiresAtUtc));
            Assert.Equal(2, await db.OutboxEvents.CountAsync(ct));
        });

    private static PostgresOrderCreation CreateService(DbContextOptions<RetailFlowDbContext> options) =>
        new(new IdempotencyExecutor(options), Options.Create(new OperationalOptions { ReservationLifetimeMinutes = LifetimeMinutes }));

    private static async Task<(Guid ActorId, Guid StoreId)> SeedAsync(RetailFlowDbContext db, CancellationToken ct,
        Guid? unavailable = null, bool missingBalance = false)
    {
        await db.Database.MigrateAsync(ct);
        var store = new Store(Guid.NewGuid(), "STORE-01", "Store", "Tampa", "FL", "US", SeededAt);
        var actor = new UserAccount
        {
            Id = Guid.NewGuid(),
            IdentityIssuer = "https://identity.invalid",
            IdentitySubject = "multi-item-test",
            CreatedAt = SeededAt
        };
        db.AddRange(store, actor);
        db.Products.AddRange(
            new Product(FirstProduct, "SKU-01", "First", null, 1m, SeededAt),
            new Product(SecondProduct, "SKU-02", "Second", null, 3m, SeededAt),
            new Product(ThirdProduct, "SKU-03", "Third", null, 3m, SeededAt));
        db.Inventory.AddRange(Cart.Where(line => !missingBalance || line.ProductId != unavailable)
            .Select(line => new InventoryBalance(store.Id, line.ProductId, SeededAt,
                onHand: line.ProductId == unavailable ? line.Quantity : 10, reserved: 1)));
        await db.SaveChangesAsync(ct);
        return (actor.Id, store.Id);
    }

    private static Task<List<BalanceState>> ReadBalancesAsync(RetailFlowDbContext db, CancellationToken ct) =>
        db.Inventory.AsNoTracking().OrderBy(row => row.ProductId)
            .Select(row => new BalanceState(row.ProductId, row.OnHand, row.Reserved, row.UpdatedAtUtc)).ToListAsync(ct);

    private static async Task AssertNoOrderEffectsAsync(RetailFlowDbContext db, List<BalanceState> baseline, CancellationToken ct)
    {
        Assert.Equal(baseline, await ReadBalancesAsync(db, ct));
        Assert.False(await db.Orders.AnyAsync(ct));
        Assert.False(await db.Set<OrderItem>().AnyAsync(ct));
        Assert.False(await db.StockReservations.AnyAsync(ct));
        Assert.False(await db.InventoryMovements.AnyAsync(ct));
        Assert.False(await db.OutboxEvents.AnyAsync(ct));
        Assert.False(await db.IdempotencyRecords.AnyAsync(ct));
    }

    private sealed record BalanceState(Guid ProductId, int OnHand, int Reserved, DateTime UpdatedAtUtc);
}
