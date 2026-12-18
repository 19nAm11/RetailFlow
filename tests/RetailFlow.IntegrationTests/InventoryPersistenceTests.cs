using System.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Persistence;
using Xunit;

namespace RetailFlow.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
[Trait("Category", "PostgreSql")]
public sealed class InventoryPersistenceTests(PostgreSqlTestDatabase database)
{
    private static readonly DateTime CreatedAt = new(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(-1, 0, 0, "ck_inventory_on_hand_nonnegative")]
    [InlineData(0, -1, 0, "ck_inventory_reserved_nonnegative")]
    [InlineData(2, 3, 0, "ck_inventory_reserved_within_on_hand")]
    [InlineData(0, 0, -1, "ck_inventory_reorder_threshold_nonnegative")]
    public Task PostgreSqlRejectsInvalidQuantities(int onHand, int reserved, int threshold, string constraintName) =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync(cancellationToken);
            var (storeId, productId) = await SeedCatalogAsync(db, "01", cancellationToken);

            var failure = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO retailflow.inventory (store_id, product_id, on_hand, reserved, reorder_threshold, updated_at)
                VALUES ({storeId}, {productId}, {onHand}, {reserved}, {threshold}, {CreatedAt});
                """, cancellationToken));

            Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
            Assert.Equal(constraintName, failure.ConstraintName);

            db.Inventory.Add(new InventoryBalance(storeId, productId, CreatedAt, onHand: 4, reserved: 1, reorderThreshold: 2));
            await db.SaveChangesAsync(cancellationToken);
            var updateFailure = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE retailflow.inventory SET on_hand = {onHand}, reserved = {reserved}, reorder_threshold = {threshold}
                WHERE store_id = {storeId} AND product_id = {productId};
                """, cancellationToken));
            Assert.Equal(PostgresErrorCodes.CheckViolation, updateFailure.SqlState);
            Assert.Equal(constraintName, updateFailure.ConstraintName);
            var balance = await db.Inventory.AsNoTracking().SingleAsync(cancellationToken);
            Assert.Equal((4, 1, 3, 2), (balance.OnHand, balance.Reserved, balance.Available, balance.ReorderThreshold));
        });

    [Fact]
    public Task NaiveReadModifyWriteLosesAReceiptEvenWithReadCommittedTransactionsAndQuantityChecks() =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync(ct);
            var (storeId, productId) = await SeedCatalogAsync(db, "01", ct);
            db.Inventory.Add(new InventoryBalance(storeId, productId, CreatedAt, onHand: 10, reserved: 3));
            await db.SaveChangesAsync(ct);

            await using var first = new NpgsqlConnection(db.Database.GetConnectionString());
            await using var second = new NpgsqlConnection(db.Database.GetConnectionString());
            await first.OpenAsync(ct);
            await second.OpenAsync(ct);
            await using var firstTransaction = await first.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await using var secondTransaction = await second.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

            var firstSnapshot = await ReadOnHandAsync(firstTransaction);
            var secondSnapshot = await ReadOnHandAsync(secondTransaction);
            Assert.Equal((10, 10), (firstSnapshot, secondSnapshot));

            await WriteAbsoluteQuantityAsync(firstTransaction, firstSnapshot + 5);
            await firstTransaction.CommitAsync(ct);
            await WriteAbsoluteQuantityAsync(secondTransaction, secondSnapshot + 7);
            await secondTransaction.CommitAsync(ct);

            // Both updates pass the constraints, but the stale absolute write loses the first receipt.
            var saved = await db.Inventory.AsNoTracking().SingleAsync(ct);
            Assert.Equal((17, 3, 14), (saved.OnHand, saved.Reserved, saved.Available));
            Assert.Equal(5, (10 + 5 + 7) - saved.OnHand);

            async Task<int> ReadOnHandAsync(NpgsqlTransaction transaction)
            {
                await using var select = new NpgsqlCommand("""
                    SELECT on_hand FROM retailflow.inventory WHERE store_id = $1 AND product_id = $2
                    """, transaction.Connection, transaction);
                select.Parameters.AddWithValue(storeId);
                select.Parameters.AddWithValue(productId);
                return Assert.IsType<int>(await select.ExecuteScalarAsync(ct));
            }

            async Task WriteAbsoluteQuantityAsync(NpgsqlTransaction transaction, int quantity)
            {
                await using var update = new NpgsqlCommand("""
                    UPDATE retailflow.inventory SET on_hand = $3 WHERE store_id = $1 AND product_id = $2
                    """, transaction.Connection, transaction);
                update.Parameters.AddWithValue(storeId);
                update.Parameters.AddWithValue(productId);
                update.Parameters.AddWithValue(quantity);
                Assert.Equal(1, await update.ExecuteNonQueryAsync(ct));
            }
        });

    [Fact]
    public Task OnlyTheStoreAndProductPairMustBeUnique() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync(cancellationToken);
            var (storeId, productId) = await SeedCatalogAsync(db, "01", cancellationToken);
            var (otherStoreId, otherProductId) = await SeedCatalogAsync(db, "02", cancellationToken);

            db.Inventory.AddRange(
                new InventoryBalance(storeId, productId, CreatedAt),
                new InventoryBalance(storeId, otherProductId, CreatedAt),
                new InventoryBalance(otherStoreId, productId, CreatedAt));
            await db.SaveChangesAsync(cancellationToken);
            Assert.Equal(3, await db.Inventory.CountAsync(cancellationToken));

            var failure = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO retailflow.inventory (store_id, product_id, updated_at)
                VALUES ({storeId}, {productId}, {CreatedAt});
                """, cancellationToken));

            Assert.Equal(PostgresErrorCodes.UniqueViolation, failure.SqlState);
            Assert.Equal("pk_inventory", failure.ConstraintName);
        });

    [Theory]
    [InlineData(true, "fk_inventory_stores")]
    [InlineData(false, "fk_inventory_products")]
    public Task InventoryRequiresExistingStoreAndProduct(bool unknownStore, string constraintName) =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync(cancellationToken);
            var (storeId, productId) = await SeedCatalogAsync(db, "01", cancellationToken);

            var failure = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO retailflow.inventory (store_id, product_id, updated_at)
                VALUES ({(unknownStore ? Guid.NewGuid() : storeId)}, {(unknownStore ? productId : Guid.NewGuid())}, {CreatedAt});
                """, cancellationToken));

            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, failure.SqlState);
            Assert.Equal(constraintName, failure.ConstraintName);
        });

    [Fact]
    public Task ZeroDefaultsAndCalculatedAvailabilityRoundTrip() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync(cancellationToken);
            var (storeId, productId) = await SeedCatalogAsync(db, "01", cancellationToken);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO retailflow.inventory (store_id, product_id, updated_at)
                VALUES ({storeId}, {productId}, {CreatedAt});
                """, cancellationToken);

            var balance = await db.Inventory.SingleAsync(cancellationToken);
            Assert.Equal(0, balance.OnHand);
            Assert.Equal(0, balance.Reserved);
            Assert.Equal(0, balance.ReorderThreshold);
            Assert.Equal(0, balance.Available);

            var updatedAt = CreatedAt.AddMinutes(1);
            balance.SetQuantities(8, 3, updatedAt);
            balance.SetReorderThreshold(12, updatedAt);
            await db.SaveChangesAsync(cancellationToken);

            var saved = await db.Inventory.AsNoTracking().SingleAsync(cancellationToken);
            Assert.Equal(storeId, saved.StoreId);
            Assert.Equal(productId, saved.ProductId);
            Assert.Equal(5, saved.Available);
            Assert.Equal(12, saved.ReorderThreshold);
            Assert.Equal(updatedAt, saved.UpdatedAtUtc);
            Assert.Equal(DateTimeKind.Utc, saved.UpdatedAtUtc.Kind);

            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE retailflow.inventory SET reserved = on_hand WHERE store_id = {storeId} AND product_id = {productId};
                """, cancellationToken);
            await db.Entry(balance).ReloadAsync(cancellationToken);
            Assert.Equal(balance.OnHand, balance.Reserved);
            Assert.Equal(0, balance.Available);
        });

    private static async Task<(Guid StoreId, Guid ProductId)> SeedCatalogAsync(
        RetailFlowDbContext db, string suffix, CancellationToken cancellationToken)
    {
        var store = new Store(Guid.NewGuid(), $"STORE-{suffix}", "Test Store", "Tampa", "FL", "US", CreatedAt);
        var product = new Product(Guid.NewGuid(), $"SKU-{suffix}", "Test Product", null, 1m, CreatedAt);
        db.Stores.Add(store);
        db.Products.Add(product);
        await db.SaveChangesAsync(cancellationToken);
        return (store.Id, product.Id);
    }
}
