using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using RetailFlow.Application.Inventory;
using RetailFlow.Domain.Inventory;
using RetailFlow.Infrastructure.Persistence;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class InventoryApplicationTests
{
    [Theory]
    [InlineData(10, 3, InventoryMovementKind.Receipt, 5, InventoryMovementKind.Receipt, 7, 22, 2)]
    [InlineData(13, 4, InventoryMovementKind.Correction, -3, InventoryMovementKind.Correction, -6, 4, 2)]
    [InlineData(10, 4, InventoryMovementKind.Correction, -6, InventoryMovementKind.Correction, -6, 4, 1)]
    [InlineData(10, 4, InventoryMovementKind.Receipt, 7, InventoryMovementKind.Correction, -6, 11, 2)]
    [InlineData(10, 4, InventoryMovementKind.Correction, 3, InventoryMovementKind.Correction, -4, 9, 2)]
    public Task SimultaneousWritesToExistingBalancePreserveEveryCommittedDelta(int initialOnHand, int reserved,
        InventoryMovementKind firstKind, int firstDelta, InventoryMovementKind secondKind, int secondDelta, int finalOnHand, int appliedCount) =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var command = await SeedAsync(db, ct);
            db.Inventory.Add(new InventoryBalance(command.StoreId, command.ProductId, DateTime.UtcNow,
                onHand: initialOnHand, reserved: reserved, reorderThreshold: 2));
            await db.SaveChangesAsync(ct);

            var probe = new InventoryWriteProbe(InventoryWriteProbe.LockBalance, expectedAttempts: 2);
            using var provider = CreateProvider(db, probe);
            await using var first = provider.CreateAsyncScope();
            await using var second = provider.CreateAsyncScope();
            var firstCommand = command with { QuantityDelta = firstDelta };
            var secondCommand = command with { QuantityDelta = secondDelta, CorrelationId = Guid.NewGuid() };
            var results = await Task.WhenAll(WriteAsync(first.ServiceProvider.GetRequiredService<InventoryService>(), firstCommand, firstKind),
                WriteAsync(second.ServiceProvider.GetRequiredService<InventoryService>(), secondCommand, secondKind));

            Assert.Equal(2, probe.Attempts);
            Assert.Equal(appliedCount, results.Count(result => result.Status == StockAdjustmentStatus.Applied));
            Assert.Equal(2 - appliedCount, results.Count(result => result.Status == StockAdjustmentStatus.InsufficientAvailableStock));
            var balance = await db.Inventory.AsNoTracking().SingleAsync(ct);
            Assert.Equal((finalOnHand, reserved, finalOnHand - reserved, 2),
                (balance.OnHand, balance.Reserved, balance.Available, balance.ReorderThreshold));

            var movements = await db.InventoryMovements.AsNoTracking().ToListAsync(ct);
            Assert.Equal(appliedCount, movements.Count);
            var firstApplied = Assert.Single(movements, movement => movement.OnHandBefore == initialOnHand);
            if (appliedCount == 2)
            {
                var secondApplied = Assert.Single(movements, movement => movement.Id != firstApplied.Id);
                Assert.Equal(firstApplied.OnHandAfter, secondApplied.OnHandBefore);
            }

            Assert.Equal(finalOnHand, initialOnHand + movements.Sum(movement => movement.OnHandDelta));
            Assert.All(movements, movement =>
            {
                Assert.Equal((reserved, reserved), (movement.ReservedBefore, movement.ReservedAfter));
                Assert.InRange(reserved, 0, Math.Min(movement.OnHandBefore, movement.OnHandAfter));
            });
            Assert.Equal(movements.Select(movement => movement.EventId!.Value).Order(),
                (await db.OutboxEvents.AsNoTracking().Select(outbox => outbox.EventId).ToListAsync(ct)).Order());
            Assert.Equal(movements.Select(movement => movement.Id).Order(),
                results.Where(result => result.Movement is not null).Select(result => result.Movement!.Id).Order());

            Task<StockAdjustmentResult> WriteAsync(InventoryService service, StockAdjustment input, InventoryMovementKind kind) =>
                kind == InventoryMovementKind.Receipt ? service.ReceiveStockAsync(input, ct)
                    : service.AdjustStockAsync(input with { Reason = "CYCLE_COUNT" }, ct);
        });

    [Fact]
    public Task StockWriteCanCommitWhileAnotherTransactionHoldsABalanceKeyShareLock() => database.RunAsync(async (options, ct) =>
    {
        await using var db = new RetailFlowDbContext(options);
        var command = await SeedAsync(db, ct);
        db.Inventory.Add(new InventoryBalance(command.StoreId, command.ProductId, DateTime.UtcNow, onHand: 10, reserved: 2));
        await db.SaveChangesAsync(ct);

        await using var referenceReader = new NpgsqlConnection(db.Database.GetConnectionString());
        await referenceReader.OpenAsync(ct);
        await using var referenceTransaction = await referenceReader.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await using var keyShare = new NpgsqlCommand("""
            SELECT on_hand FROM retailflow.inventory WHERE store_id = $1 AND product_id = $2 FOR KEY SHARE
            """, referenceReader, referenceTransaction);
        keyShare.Parameters.AddWithValue(command.StoreId);
        keyShare.Parameters.AddWithValue(command.ProductId);
        Assert.Equal(10, await keyShare.ExecuteScalarAsync(ct));

        using var provider = CreateProvider(db);
        await using var scope = provider.CreateAsyncScope();
        using var writeTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        writeTimeout.CancelAfter(TimeSpan.FromSeconds(15));
        var result = await scope.ServiceProvider.GetRequiredService<InventoryService>().ReceiveStockAsync(command, writeTimeout.Token);
        Assert.Equal(StockAdjustmentStatus.Applied, result.Status);

        // The holder keeps its lock until the stock write has committed.
        await referenceTransaction.CommitAsync(ct);
        var balance = await db.Inventory.AsNoTracking().SingleAsync(ct);
        Assert.Equal((15, 2, 13), (balance.OnHand, balance.Reserved, balance.Available));
    });
}
