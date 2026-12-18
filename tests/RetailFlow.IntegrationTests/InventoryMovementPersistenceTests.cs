using Microsoft.EntityFrameworkCore;
using Npgsql;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Infrastructure.Persistence.Entities;
using Xunit;

namespace RetailFlow.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
[Trait("Category", "PostgreSql")]
public sealed class InventoryMovementPersistenceTests(PostgreSqlTestDatabase database)
{
    private static readonly DateTime CreatedAt = new(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime MovedAt = CreatedAt.AddMinutes(1);

    [Theory]
    [InlineData(InventoryMovementKind.Receipt, 3, 13, 4, false)]
    [InlineData(InventoryMovementKind.Correction, 2, 12, 4, false)]
    [InlineData(InventoryMovementKind.Correction, -3, 7, 4, false)]
    [InlineData(InventoryMovementKind.Confirm, 2, 8, 2, false)]
    [InlineData(InventoryMovementKind.Release, 2, 10, 2, false)]
    [InlineData(InventoryMovementKind.Release, 2, 10, 2, true)]
    public Task MovementMatchesCommittedInventory(
        InventoryMovementKind kind, int quantity, int expectedOnHand, int expectedReserved, bool useWorker) =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var (balance, userId) = await SeedAsync(db, cancellationToken);
            var movementId = Guid.NewGuid();
            var correlationId = Guid.NewGuid();
            Guid? actorId = useWorker ? null : userId;
            var workerName = useWorker ? "reservation-expiry" : null;
            var reason = useWorker ? null : "Stock transaction";

            balance.ApplyMovement(movementId, kind, quantity, reason, correlationId, MovedAt, actorId, workerName);
            await db.SaveChangesAsync(cancellationToken);

            await using var verification = new RetailFlowDbContext(options);
            var stored = await verification.InventoryMovements.SingleAsync(cancellationToken);
            var current = await verification.Inventory.SingleAsync(cancellationToken);
            Assert.Equal(movementId, stored.Id);
            Assert.Equal(current.StoreId, stored.StoreId);
            Assert.Equal(current.ProductId, stored.ProductId);
            Assert.Equal(kind, stored.Kind);
            Assert.Equal(correlationId, stored.CorrelationId);
            Assert.Equal(reason, stored.Reason);
            Assert.Equal(actorId, stored.ActorUserId);
            Assert.Equal(workerName, stored.WorkerName);
            Assert.Equal(MovedAt, stored.OccurredAtUtc);
            Assert.Equal(DateTimeKind.Utc, stored.OccurredAtUtc.Kind);
            Assert.Equal(MovedAt, current.UpdatedAtUtc);
            Assert.Equal(10, stored.OnHandBefore);
            Assert.Equal(4, stored.ReservedBefore);
            Assert.Equal(expectedOnHand, stored.OnHandAfter);
            Assert.Equal(expectedReserved, stored.ReservedAfter);
            Assert.Equal(expectedOnHand - 10, stored.OnHandDelta);
            Assert.Equal(expectedReserved - 4, stored.ReservedDelta);
            Assert.Equal(stored.OnHandAfter, current.OnHand);
            Assert.Equal(stored.ReservedAfter, current.Reserved);
        });

    [Fact]
    public Task RejectedMovementLeavesTheBalanceAndHistoryUnchanged() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var (balance, userId) = await SeedAsync(db, cancellationToken);

            Assert.Throws<ArgumentOutOfRangeException>(() => balance.ApplyMovement(Guid.NewGuid(),
                InventoryMovementKind.Release, 5, null, Guid.NewGuid(), MovedAt, userId));
            Assert.Equal(4, balance.Reserved);
            Assert.Equal(CreatedAt, balance.UpdatedAtUtc);
            Assert.Equal(0, await db.SaveChangesAsync(cancellationToken));

            balance.ApplyMovement(Guid.NewGuid(), InventoryMovementKind.Receipt, 3, "Stock received", Guid.NewGuid(),
                MovedAt, actorUserId: Guid.NewGuid());
            var failure = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(cancellationToken));
            var postgres = Assert.IsType<PostgresException>(failure.InnerException);
            Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, postgres.SqlState);
            Assert.Equal("fk_inventory_movements_users", postgres.ConstraintName);

            await using var verification = new RetailFlowDbContext(options);
            var current = await verification.Inventory.SingleAsync(cancellationToken);
            Assert.Equal(10, current.OnHand);
            Assert.Equal(4, current.Reserved);
            Assert.Equal(CreatedAt, current.UpdatedAtUtc);
            Assert.Empty(await verification.InventoryMovements.ToListAsync(cancellationToken));
        });

    [Fact]
    public Task ConcurrentMovementWithAStaleSnapshotIsRolledBack() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var (balance, userId) = await SeedAsync(db, cancellationToken);
            await using var staleDb = new RetailFlowDbContext(options);
            var staleBalance = await staleDb.Inventory.SingleAsync(cancellationToken);

            var first = balance.ApplyMovement(Guid.NewGuid(), InventoryMovementKind.Receipt, 2, "First receipt",
                Guid.NewGuid(), MovedAt, userId);
            await db.SaveChangesAsync(cancellationToken);
            staleBalance.ApplyMovement(Guid.NewGuid(), InventoryMovementKind.Receipt, 3, "Second receipt",
                Guid.NewGuid(), MovedAt.AddMinutes(1), userId);
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => staleDb.SaveChangesAsync(cancellationToken));

            await using var verification = new RetailFlowDbContext(options);
            var stored = await verification.InventoryMovements.SingleAsync(cancellationToken);
            var current = await verification.Inventory.SingleAsync(cancellationToken);
            Assert.Equal(first.Id, stored.Id);
            Assert.Equal(12, current.OnHand);
            Assert.Equal(stored.OnHandAfter, current.OnHand);
            Assert.Equal(stored.ReservedAfter, current.Reserved);
        });

    [Fact]
    public Task PostgreSqlRejectsMovementDeltasThatDoNotMatchTheKind() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var (balance, userId) = await SeedAsync(db, cancellationToken);

            var failure = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO retailflow.inventory_movements (id, store_id, product_id, kind, actor_user_id, correlation_id,
                    occurred_at, on_hand_before, on_hand_after, reserved_before, reserved_after)
                VALUES ({Guid.NewGuid()}, {balance.StoreId}, {balance.ProductId}, 'confirm', {userId}, {Guid.NewGuid()},
                    {MovedAt}, 10, 8, 4, 3);
                """, cancellationToken));

            Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
            Assert.Equal("ck_inventory_movements_kind_deltas", failure.ConstraintName);
        });

    [Fact]
    public Task SavedMovementHistoryRejectsBulkUpdatesDeletesAndTruncation() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var (balance, userId) = await SeedAsync(db, cancellationToken);
            var movement = balance.ApplyMovement(Guid.NewGuid(), InventoryMovementKind.Receipt, 3, "Stock received",
                Guid.NewGuid(), MovedAt, userId);
            await db.SaveChangesAsync(cancellationToken);
            var history = db.InventoryMovements.Where(row => row.Id == movement.Id);

            var update = await Assert.ThrowsAsync<PostgresException>(() => history.ExecuteUpdateAsync(
                changes => changes.SetProperty(row => row.Reason, "Rewritten"), cancellationToken));
            var delete = await Assert.ThrowsAsync<PostgresException>(() => history.ExecuteDeleteAsync(cancellationToken));
            var truncate = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync(
                "TRUNCATE TABLE retailflow.inventory_movements", cancellationToken));
            Assert.Equal(PostgresErrorCodes.CheckViolation, update.SqlState);
            Assert.Equal(PostgresErrorCodes.CheckViolation, delete.SqlState);
            Assert.Equal(PostgresErrorCodes.CheckViolation, truncate.SqlState);
            Assert.Equal("Stock received", (await history.AsNoTracking().SingleAsync(cancellationToken)).Reason);
        });

    private static async Task<(InventoryBalance Balance, Guid UserId)> SeedAsync(
        RetailFlowDbContext db, CancellationToken cancellationToken)
    {
        await db.Database.MigrateAsync(cancellationToken);
        var store = new Store(Guid.NewGuid(), "STORE-01", "Store", "Tampa", "FL", "US", CreatedAt);
        var product = new Product(Guid.NewGuid(), "SKU-01", "Product", null, 1m, CreatedAt);
        var user = new UserAccount
        {
            Id = Guid.NewGuid(),
            IdentityIssuer = "https://identity.invalid",
            IdentitySubject = "inventory-test",
            CreatedAt = CreatedAt
        };
        var balance = new InventoryBalance(store.Id, product.Id, CreatedAt, onHand: 10, reserved: 4);
        db.Stores.Add(store);
        db.Products.Add(product);
        db.UserAccounts.Add(user);
        db.Inventory.Add(balance);
        await db.SaveChangesAsync(cancellationToken);
        return (balance, user.Id);
    }
}
