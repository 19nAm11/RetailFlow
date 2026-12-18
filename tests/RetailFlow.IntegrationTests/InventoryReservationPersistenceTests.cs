using System.Data;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Persistence;
using Xunit;

namespace RetailFlow.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
[Trait("Category", "PostgreSql")]
public sealed class InventoryReservationPersistenceTests(PostgreSqlTestDatabase database)
{
    private static readonly DateTime CreatedAt = new(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(10, 4, 6)]
    [InlineData(int.MaxValue, int.MaxValue - 1, 1)]
    public Task ReservationCanUseExactlyTheAvailableStock(int onHand, int reserved, int quantity) =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var (storeId, productId) = await SeedAsync(db, onHand, reserved, ct);

            var updated = Assert.IsType<InventoryBalance>(await ReserveAsync(options, storeId, productId, quantity, ct));
            Assert.Equal((onHand, reserved + quantity, 0, 2),
                (updated.OnHand, updated.Reserved, updated.Available, updated.ReorderThreshold));
            Assert.True(updated.UpdatedAtUtc > CreatedAt);

            var saved = await db.Inventory.AsNoTracking().SingleAsync(ct);
            Assert.Equal((storeId, productId, onHand, reserved + quantity, updated.UpdatedAtUtc),
                (saved.StoreId, saved.ProductId, saved.OnHand, saved.Reserved, saved.UpdatedAtUtc));
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task InsufficientOrMissingStockLeavesInventoryUnchanged(bool hasBalance) =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var (storeId, productId) = await SeedAsync(db, hasBalance ? 10 : null, 4, ct);

            Assert.Null(await ReserveAsync(options, storeId, productId, 7, ct));

            var saved = await db.Inventory.AsNoTracking().SingleOrDefaultAsync(ct);
            if (hasBalance)
            {
                Assert.NotNull(saved);
                Assert.Equal((10, 4, 6, CreatedAt), (saved.OnHand, saved.Reserved, saved.Available, saved.UpdatedAtUtc));
            }
            else
            {
                Assert.Null(saved);
            }
        });

    [Theory]
    [InlineData(6, 1)]
    [InlineData(3, 2)]
    public Task CompetingTransactionsReserveOnlyWhatFits(int quantity, int successfulCount) =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var (storeId, productId) = await SeedAsync(db, 10, 4, ct);
            var probe = new InventoryWriteProbe("UPDATE retailflow.inventory", expectedAttempts: 2);
            var concurrentOptions = new DbContextOptionsBuilder<RetailFlowDbContext>(options)
                .AddInterceptors(probe).Options;

            var results = await Task.WhenAll(
                ReserveAsync(concurrentOptions, storeId, productId, quantity, ct),
                ReserveAsync(concurrentOptions, storeId, productId, quantity, ct));

            Assert.Equal(2, probe.Attempts);
            Assert.Equal(2 - successfulCount, results.Count(result => result is null));
            var expectedReserved = Enumerable.Range(1, successfulCount).Select(index => 4 + index * quantity);
            Assert.Equal(expectedReserved, results.OfType<InventoryBalance>().Select(balance => balance.Reserved).Order());
            var saved = await db.Inventory.AsNoTracking().SingleAsync(ct);
            Assert.Equal((10, 10, 0), (saved.OnHand, saved.Reserved, saved.Available));
        });

    [Fact]
    public Task AReservationIsRemovedWhenTheCallerRollsBack() =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var (storeId, productId) = await SeedAsync(db, 10, 4, ct);

            var updated = Assert.IsType<InventoryBalance>(await ReserveAsync(options, storeId, productId, 6, ct, commit: false));
            Assert.Equal(10, updated.Reserved);
            var saved = await db.Inventory.AsNoTracking().SingleAsync(ct);
            Assert.Equal((10, 4, 6, CreatedAt), (saved.OnHand, saved.Reserved, saved.Available, saved.UpdatedAtUtc));
        });

    [Fact]
    public async Task ReservationRequiresAnExplicitTransaction()
    {
        var options = new DbContextOptionsBuilder<RetailFlowDbContext>();
        options.UseRetailFlowPostgres("Host=127.0.0.1;Port=1;Database=retailflow_test");
        await using var db = new RetailFlowDbContext(options.Options);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresInventoryReservation.TryReserveAsync(db, Guid.NewGuid(), Guid.NewGuid(), 1, CancellationToken.None));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public Task ReservationRequiresPositiveQuantity(int quantity) =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var (storeId, productId) = await SeedAsync(db, 10, 4, ct);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ReserveAsync(options, storeId, productId, quantity, ct));
            Assert.Equal(4, (await db.Inventory.AsNoTracking().SingleAsync(ct)).Reserved);
        });

    private static async Task<InventoryBalance?> ReserveAsync(DbContextOptions<RetailFlowDbContext> options, Guid storeId,
        Guid productId, int quantity, CancellationToken cancellationToken, bool commit = true)
    {
        await using var db = new RetailFlowDbContext(options);
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
            var result = await PostgresInventoryReservation.TryReserveAsync(db, storeId, productId, quantity, token);
            if (commit)
            {
                await transaction.CommitAsync(token);
            }

            return result;
        }, cancellationToken);
    }

    private static async Task<(Guid StoreId, Guid ProductId)> SeedAsync(
        RetailFlowDbContext db, int? onHand, int reserved, CancellationToken cancellationToken)
    {
        await db.Database.MigrateAsync(cancellationToken);
        var store = new Store(Guid.NewGuid(), "STORE-01", "Store", "Tampa", "FL", "US", CreatedAt);
        var product = new Product(Guid.NewGuid(), "SKU-01", "Bottle", null, 1m, CreatedAt);
        db.AddRange(store, product);
        if (onHand.HasValue)
        {
            db.Inventory.Add(new InventoryBalance(store.Id, product.Id, CreatedAt, onHand.Value, reserved, reorderThreshold: 2));
        }

        await db.SaveChangesAsync(cancellationToken);
        return (store.Id, product.Id);
    }
}
