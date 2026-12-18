using System.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RetailFlow.Application.Catalog;
using RetailFlow.Application.Events;
using RetailFlow.Application.Inventory;
using RetailFlow.Domain.Inventory;

namespace RetailFlow.Infrastructure.Persistence;

internal sealed class PostgresInventoryPersistence(RetailFlowDbContext readDb, DbContextOptions<RetailFlowDbContext> options,
    IntegrationEventJsonContext eventJson) : IInventoryPersistence
{
    public Task<InventoryDetails?> GetStockAsync(Guid storeId, Guid productId, CancellationToken cancellationToken) =>
        (from product in readDb.Products.AsNoTracking()
         where product.Id == productId && readDb.Stores.Any(store => store.Id == storeId)
         join balance in readDb.Inventory.Where(balance => balance.StoreId == storeId) on product.Id equals balance.ProductId into matches
         from balance in matches.DefaultIfEmpty()
         select new InventoryDetails(storeId, product.Id, product.Sku,
             (int?)balance.OnHand ?? 0, (int?)balance.Reserved ?? 0, (int?)(balance.OnHand - balance.Reserved) ?? 0,
             (DateTime?)balance.UpdatedAtUtc, (int?)balance.ReorderThreshold)).SingleOrDefaultAsync(cancellationToken);

    public Task<List<InventoryListItem>> ListStockAsync(Guid storeId, InventoryListOptions options, ProductListPosition? after,
        CancellationToken cancellationToken)
    {
        var products = readDb.Products.AsNoTracking().SearchByNameOrSku(options.Search);
        if (options.Sku is { } sku)
        {
            products = products.Where(product => product.Sku == sku);
        }

        var stock = readDb.Inventory.AsNoTracking().Where(balance => balance.StoreId == storeId);
        if (options.ProductId is { } productId)
        {
            stock = stock.Where(balance => balance.ProductId == productId);
        }

        if (options.StrictlyBelowThreshold)
        {
            stock = stock.Where(balance => balance.OnHand - balance.Reserved < balance.ReorderThreshold);
        }
        else if (options.LowStockOnly)
        {
            stock = stock.Where(balance => balance.OnHand - balance.Reserved <= balance.ReorderThreshold);
        }

        var balances = from balance in stock
                       join product in products on balance.ProductId equals product.Id
                       select new { Balance = balance, Product = product };
        var keyed = options.SortByName ? balances.Select(row => new { row.Balance, row.Product, Key = row.Product.Name })
            : balances.Select(row => new { row.Balance, row.Product, Key = row.Product.Sku });
        if (after is not null)
        {
            var key = after.Key;
            var id = after.Id;
            keyed = options.Descending
                ? keyed.Where(row => EF.Functions.LessThan(ValueTuple.Create(row.Key, row.Balance.ProductId), ValueTuple.Create(key, id)))
                : keyed.Where(row => EF.Functions.GreaterThan(ValueTuple.Create(row.Key, row.Balance.ProductId), ValueTuple.Create(key, id)));
        }

        var ordered = options.Descending ? keyed.OrderByDescending(row => row.Key).ThenByDescending(row => row.Balance.ProductId)
            : keyed.OrderBy(row => row.Key).ThenBy(row => row.Balance.ProductId);
        return ordered.Take(options.Limit + 1).Select(row => new InventoryListItem(row.Balance.StoreId, row.Balance.ProductId,
            row.Product.Sku, row.Product.Name, row.Product.UnitPrice, row.Product.Currency, row.Product.IsActive,
            row.Balance.OnHand, row.Balance.Reserved, row.Balance.OnHand - row.Balance.Reserved, row.Balance.UpdatedAtUtc,
            row.Balance.ReorderThreshold))
            .ToListAsync(cancellationToken);
    }

    public Task<ReorderThresholdStatus> SetReorderThresholdAsync(Guid storeId, Guid productId, int threshold, CancellationToken cancellationToken)
    {
        var verifyCommit = false;
        return readDb.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var db = new RetailFlowDbContext(options);
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
            if (await LockStoreAsync(db, storeId, token) is not true)
            {
                return ReorderThresholdStatus.StoreUnavailable;
            }

            var balance = await LockBalanceAsync(db, storeId, productId, token);
            if (balance is null)
            {
                return ReorderThresholdStatus.BalanceNotFound;
            }

            if (verifyCommit)
            {
                // A later threshold write may have committed after the lost acknowledgment.
                return balance.ReorderThreshold == threshold ? ReorderThresholdStatus.Applied : ReorderThresholdStatus.UpdateConflict;
            }

            balance.SetReorderThreshold(threshold, await ReadDecisionTimeAsync(db, balance, token));
            if (!await TrySaveBalanceAsync(db, token))
            {
                return ReorderThresholdStatus.UpdateConflict;
            }

            verifyCommit = true;
            try
            {
                await transaction.CommitAsync(token);
            }
            catch (PostgresException error) when (error.SqlState is PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected)
            {
                // PostgreSQL explicitly aborted the transaction, so a full retry is safe.
                verifyCommit = false;
                throw;
            }

            return ReorderThresholdStatus.Applied;
        }, cancellationToken);
    }

    public Task<InventoryMovementDetails?> GetMovementAsync(Guid storeId, Guid movementId, CancellationToken cancellationToken) =>
        (from movement in readDb.InventoryMovements.AsNoTracking()
         where movement.StoreId == storeId && movement.Id == movementId
         join product in readDb.Products on movement.ProductId equals product.Id
         select new InventoryMovementDetails(movement, product.Sku)).SingleOrDefaultAsync(cancellationToken);

    public Task<List<InventoryMovementDetails>> ListMovementsAsync(Guid storeId, MovementHistoryOptions options,
        MovementHistoryPosition? after, CancellationToken cancellationToken)
    {
        var movements = readDb.InventoryMovements.AsNoTracking().Where(movement => movement.StoreId == storeId);
        if (options.ProductId is { } productId)
        {
            movements = movements.Where(movement => movement.ProductId == productId);
        }

        if (options.OrderId is { } orderId)
        {
            movements = movements.Where(movement => movement.OrderId == orderId);
        }

        if (options.Kind is { } kind)
        {
            movements = movements.Where(movement => movement.Kind == kind);
        }

        if (options.ByWorker is { } byWorker)
        {
            movements = movements.Where(movement => (movement.WorkerName != null) == byWorker);
        }

        if (options.OccurredFrom is { } from)
        {
            movements = movements.Where(movement => movement.OccurredAtUtc >= from);
        }

        if (options.OccurredBefore is { } before)
        {
            movements = movements.Where(movement => movement.OccurredAtUtc < before);
        }

        if (after is not null)
        {
            var time = after.OccurredAt;
            var id = after.Id;
            movements = options.Descending
                ? movements.Where(row => EF.Functions.LessThan(ValueTuple.Create(row.OccurredAtUtc, row.Id), ValueTuple.Create(time, id)))
                : movements.Where(row => EF.Functions.GreaterThan(ValueTuple.Create(row.OccurredAtUtc, row.Id), ValueTuple.Create(time, id)));
        }

        var rows = from movement in movements
                   join product in readDb.Products on movement.ProductId equals product.Id
                   select new { Movement = movement, product.Sku };
        var ordered = options.Descending
            ? rows.OrderByDescending(row => row.Movement.OccurredAtUtc).ThenByDescending(row => row.Movement.Id)
            : rows.OrderBy(row => row.Movement.OccurredAtUtc).ThenBy(row => row.Movement.Id);
        return ordered.Take(options.Limit + 1).Select(row => new InventoryMovementDetails(row.Movement, row.Sku)).ToListAsync(cancellationToken);
    }

    public Task<StockAdjustmentResult> AdjustAsync(Guid storeId, Guid productId,
        Func<InventoryBalance, DateTime, StockAdjustmentResult> apply, CancellationToken cancellationToken)
    {
        StockAdjustmentResult? commitAttempt = null;
        return readDb.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var db = new RetailFlowDbContext(options);
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);

            // Acquire parent locks before the balance lock. The store lock also serializes deactivation.
            var storeActive = await LockStoreAsync(db, storeId, token);
            if (storeActive is null)
            {
                return new StockAdjustmentResult(StockAdjustmentStatus.StoreNotFound);
            }

            if (!storeActive.Value)
            {
                // If deactivation won after an earlier commit, recover that commit before denying new work.
                return await WasCommittedAsync() ? commitAttempt! : new StockAdjustmentResult(StockAdjustmentStatus.StoreInactive);
            }

            var products = await db.Database.SqlQuery<string>($"""
                SELECT sku AS "Value" FROM retailflow.products WHERE id = {productId} FOR KEY SHARE
                """).ToListAsync(token);
            if (products.Count == 0)
            {
                return new StockAdjustmentResult(StockAdjustmentStatus.ProductNotFound);
            }

            var balance = await LockBalanceAsync(db, storeId, productId, token);
            if (balance is null)
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO retailflow.inventory (store_id, product_id, updated_at)
                    VALUES ({storeId}, {productId}, clock_timestamp())
                    ON CONFLICT ON CONSTRAINT pk_inventory DO NOTHING
                    """, token);
                // A separate statement can see the row committed by a competing initializer.
                balance = await LockBalanceAsync(db, storeId, productId, token)
                    ?? throw new InvalidOperationException("Inventory balance is missing after initialization.");
            }

            // A retry takes the balance lock before checking the marker so it sees any prior commit.
            if (await WasCommittedAsync())
            {
                return commitAttempt!;
            }

            var result = apply(balance, await ReadDecisionTimeAsync(db, balance, token));
            if (result.Movement is not { } movement)
            {
                return result;
            }

            PostgresOutbox.StageAdjustment(db, movement, eventJson);
            if (!await TrySaveBalanceAsync(db, token))
            {
                return new StockAdjustmentResult(StockAdjustmentStatus.UpdateConflict);
            }

            commitAttempt = result with { Sku = products[0] };
            await transaction.CommitAsync(token);
            return commitAttempt;

            async Task<bool> WasCommittedAsync() => commitAttempt?.Movement is { } previous &&
                await db.InventoryMovements.AnyAsync(movement => movement.Id == previous.Id, token);
        }, cancellationToken);
    }

    private static async Task<bool> TrySaveBalanceAsync(RetailFlowDbContext db, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException error) when (error.Entries.Any(entry => entry.Entity is InventoryBalance))
        {
            return false;
        }
    }

    private static async Task<bool?> LockStoreAsync(RetailFlowDbContext db, Guid storeId, CancellationToken cancellationToken)
    {
        var stores = await db.Database.SqlQuery<bool>($"""
            SELECT is_active AS "Value" FROM retailflow.stores WHERE id = {storeId} FOR SHARE
            """).ToListAsync(cancellationToken);
        return stores.Count == 0 ? null : stores[0];
    }

    private static async Task<DateTime> ReadDecisionTimeAsync(RetailFlowDbContext db, InventoryBalance balance, CancellationToken cancellationToken)
    {
        var now = await db.Database.SqlQueryRaw<DateTime>("SELECT clock_timestamp() AS \"Value\"").SingleAsync(cancellationToken);
        return now < balance.UpdatedAtUtc ? balance.UpdatedAtUtc : now;
    }

    private static async Task<InventoryBalance?> LockBalanceAsync(RetailFlowDbContext db, Guid storeId, Guid productId,
        CancellationToken cancellationToken)
    {
        // Stock writers serialize here, and foreign-key checks can still take a key-share lock.
        var balances = await db.Inventory.FromSqlInterpolated($"""
            SELECT * FROM retailflow.inventory WHERE store_id = {storeId} AND product_id = {productId} FOR NO KEY UPDATE
            """).ToListAsync(cancellationToken);
        return balances.SingleOrDefault();
    }
}
