using Microsoft.EntityFrameworkCore;
using RetailFlow.Application.Orders;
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
public sealed class OrderPricingPersistenceTests(PostgreSqlTestDatabase database)
{
    private static readonly DateTime CreatedAt = new(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public Task NewOrdersUseTheUpdatedCatalogAndReplaysPreserveTheOriginalUsdSnapshots() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var (scope, bottle, mug, sample) = await SeedAsync(db, cancellationToken);
            (Guid, int)[] lines = [(mug.Id, 1), (sample.Id, 2), (bottle.Id, 3)];
            var hash = OrderCreationRequestHash.Compute(lines);
            var executor = new IdempotencyExecutor(options);
            var original = await executor.ExecuteAsync(scope, hash,
                (work, token) => StageOrderAsync(work, scope, lines, token), cancellationToken);
            var originalId = Assert.IsType<Guid>(original.Response?.OrderId);

            bottle.SetUnitPrice(0.29m, CreatedAt.AddMinutes(1));
            mug.SetUnitPrice(10.01m, CreatedAt.AddMinutes(1));
            await db.SaveChangesAsync(cancellationToken);

            var replay = await executor.ExecuteAsync(scope, OrderCreationRequestHash.Compute(lines.Reverse()),
                (_, _) => throw new InvalidOperationException("A replay must not read current prices."), cancellationToken);
            var second = await executor.ExecuteAsync(scope with { Key = "second-cart" }, hash,
                (work, token) => StageOrderAsync(work, scope, lines, token), cancellationToken);
            var secondId = Assert.IsType<Guid>(second.Response?.OrderId);

            Assert.Equal(IdempotencyOutcome.Replayed, replay.Outcome);
            Assert.Equal(originalId, replay.Response?.OrderId);
            Assert.NotEqual(originalId, secondId);
            Assert.Equal(2, await db.Orders.CountAsync(cancellationToken));
            var orders = new StoreReadQueries(db);
            var historical = Assert.IsType<OrderDetails>(await orders.GetOrderAsync(scope.StoreId, originalId, cancellationToken));
            var current = Assert.IsType<OrderDetails>(await orders.GetOrderAsync(scope.StoreId, secondId, cancellationToken));
            Assert.Equal(("USD", 20.29m), (historical.Currency, historical.TotalAmount));
            Assert.Equal(("USD", 10.88m), (current.Currency, current.TotalAmount));
            Assert.Equal(new[] { (0.10m, 0.30m), (19.99m, 19.99m), (0m, 0m) },
                historical.Items.Select(line => (line.UnitPrice, line.LineTotal)));
            Assert.Equal(new[] { (0.29m, 0.87m), (10.01m, 10.01m), (0m, 0m) },
                current.Items.Select(line => (line.UnitPrice, line.LineTotal)));
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task UnknownOrInactiveProductsRejectTheWholeCart(bool inactive) =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var (scope, bottle, mug, _) = await SeedAsync(db, cancellationToken);
            var unavailable = inactive ? mug.Id : Guid.NewGuid();
            if (inactive)
            {
                mug.SetActive(false, CreatedAt.AddMinutes(1));
                await db.SaveChangesAsync(cancellationToken);
            }

            (Guid, int)[] lines = [(bottle.Id, 2), (unavailable, 3)];
            var exception = await Assert.ThrowsAsync<OrderProductUnavailableException>(() =>
                new IdempotencyExecutor(options).ExecuteAsync(scope, OrderCreationRequestHash.Compute(lines),
                    (work, token) => StageOrderAsync(work, scope, lines, token), cancellationToken));

            Assert.Equal(unavailable, exception.ProductId);
            Assert.False(await db.Orders.AnyAsync(cancellationToken));
            Assert.False(await db.StockReservations.AnyAsync(cancellationToken));
            Assert.False(await db.IdempotencyRecords.AnyAsync(cancellationToken));
            Assert.False(await db.Inventory.AnyAsync(row => row.Reserved != 0, cancellationToken));
        });

    [Fact]
    public Task CatalogPriceEditWaitsUntilTheNewOrderCommitsItsSnapshots() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var observer = new RetailFlowDbContext(options);
            var (scope, bottle, _, _) = await SeedAsync(observer, cancellationToken);
            (Guid, int)[] lines = [(bottle.Id, 3)];
            var priced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var orderWrite = new IdempotencyExecutor(options).ExecuteAsync(scope, OrderCreationRequestHash.Compute(lines),
                (work, token) => StageOrderAsync(work, scope, lines, token, async waitToken =>
                {
                    priced.TrySetResult();
                    await allowCommit.Task.WaitAsync(waitToken);
                }), cancellationToken);
            await using var writer = new RetailFlowDbContext(options);
            Task<int>? priceUpdate = null;
            try
            {
                await priced.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                priceUpdate = writer.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE retailflow.products SET unit_price = {0.29m} WHERE id = {bottle.Id}
                    """, cancellationToken);
                await WaitForBlockedPriceUpdateAsync(observer, cancellationToken);
            }
            finally
            {
                allowCommit.TrySetResult();
                await orderWrite;
                if (priceUpdate is not null)
                {
                    Assert.Equal(1, await priceUpdate);
                }
            }

            var order = await observer.Orders.AsNoTracking().SingleAsync(cancellationToken);
            Assert.Equal(0.10m, Assert.Single(order.Items).UnitPrice);
            Assert.Equal(0.30m, order.TotalAmount);
            Assert.Equal(0.29m, await observer.Products.Where(product => product.Id == bottle.Id)
                .Select(product => product.UnitPrice).SingleAsync(cancellationToken));
        });

    [Fact]
    public async Task PriceSnapshotsRequireTheOrderTransaction()
    {
        var options = new DbContextOptionsBuilder<RetailFlowDbContext>();
        options.UseRetailFlowPostgres("Host=127.0.0.1;Port=1;Database=retailflow_test");
        await using var db = new RetailFlowDbContext(options.Options);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresOrderPricing.SnapshotItemsAsync(db, [(Guid.NewGuid(), 1)], CancellationToken.None));
    }

    private static async Task<IdempotencyResponse> StageOrderAsync(RetailFlowDbContext db, IdempotencyScope scope,
        (Guid ProductId, int Quantity)[] lines, CancellationToken cancellationToken, Func<CancellationToken, Task>? onPriced = null)
    {
        var store = await db.Database.SqlQuery<Guid>($"""
            SELECT id AS "Value" FROM retailflow.stores WHERE id = {scope.StoreId} FOR SHARE
            """).ToListAsync(cancellationToken);
        Assert.Equal(scope.StoreId, Assert.Single(store));
        var items = await PostgresOrderPricing.SnapshotItemsAsync(db, lines, cancellationToken);
        if (onPriced is not null)
        {
            await onPriced(cancellationToken);
        }

        var order = new Order(Guid.NewGuid(), scope.StoreId, scope.ActorUserId, CreatedAt, CreatedAt.AddMinutes(15), items);
        db.Orders.Add(order);
        foreach (var item in items)
        {
            var balance = Assert.IsType<InventoryBalance>(await PostgresInventoryReservation.TryReserveAsync(
                db, scope.StoreId, item.ProductId, item.Quantity, cancellationToken));
            db.StockReservations.Add(new StockReservation(order, balance));
        }

        return new IdempotencyResponse(201, OrderId: order.Id);
    }

    private static async Task<(IdempotencyScope Scope, Product Bottle, Product Mug, Product Sample)> SeedAsync(
        RetailFlowDbContext db, CancellationToken cancellationToken)
    {
        await db.Database.MigrateAsync(cancellationToken);
        var store = new Store(Guid.NewGuid(), "STORE-01", "Store", "Tampa", "FL", "US", CreatedAt);
        var actor = new UserAccount
        {
            Id = Guid.NewGuid(),
            IdentityIssuer = "https://identity.invalid",
            IdentitySubject = "pricing-test",
            CreatedAt = CreatedAt
        };
        var bottle = new Product(Guid.NewGuid(), "BOTTLE-01", "Bottle", null, 0.1000m, CreatedAt);
        var mug = new Product(Guid.NewGuid(), "MUG-01", "Mug", null, 19.99m, CreatedAt);
        var sample = new Product(Guid.NewGuid(), "SAMPLE-01", "Sample", null, 0m, CreatedAt);
        db.AddRange(store, actor, bottle, mug, sample);
        db.Inventory.AddRange(new[] { bottle, mug, sample }
            .Select(product => new InventoryBalance(store.Id, product.Id, CreatedAt, onHand: 20)));
        await db.SaveChangesAsync(cancellationToken);
        return (new IdempotencyScope(actor.Id, store.Id, OrderCreationRequestHash.Operation, "first-cart"), bottle, mug, sample);
    }

    private static async Task WaitForBlockedPriceUpdateAsync(RetailFlowDbContext db, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        const string sql = """
            SELECT EXISTS (
                SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid()
                    AND wait_event_type = 'Lock' AND query LIKE 'UPDATE retailflow.products SET unit_price =%'
            ) AS "Value"
            """;
        while (!await db.Database.SqlQueryRaw<bool>(sql).SingleAsync(timeout.Token))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(25), timeout.Token);
        }
    }
}
