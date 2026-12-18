using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using RetailFlow.Application.Inventory;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Infrastructure.Persistence.Entities;
using Xunit;

namespace RetailFlow.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
[Trait("Category", "PostgreSql")]
public sealed partial class InventoryApplicationTests(PostgreSqlTestDatabase database)
{
    [Fact]
    public Task FirstReceiptAndCorrectionCommitBalanceMovementAndOutboxTogether() => database.RunAsync(async (options, ct) =>
    {
        await using var db = new RetailFlowDbContext(options);
        var command = await SeedAsync(db, ct);
        using var provider = CreateProvider(db);
        await using var scope = provider.CreateAsyncScope();
        var inventory = scope.ServiceProvider.GetRequiredService<InventoryService>();

        var empty = await inventory.GetStockAsync(command.StoreId, command.ProductId, ct);
        Assert.Equal((0, 0, 0, (DateTime?)null), (empty!.OnHand, empty.Reserved, empty.Available, empty.UpdatedAt));
        Assert.Null(await inventory.GetStockAsync(Guid.NewGuid(), command.ProductId, ct));
        Assert.Null(await inventory.GetStockAsync(command.StoreId, Guid.NewGuid(), ct));
        Assert.False(await db.Inventory.AnyAsync(ct));

        var rejected = await inventory.AdjustStockAsync(command with { QuantityDelta = -1, Reason = "CYCLE_COUNT" }, ct);
        Assert.Equal(StockAdjustmentStatus.InsufficientAvailableStock, rejected.Status);
        Assert.False(await db.Inventory.AnyAsync(ct));

        var receipt = await inventory.ReceiveStockAsync(command, ct);
        var correction = await inventory.AdjustStockAsync(command with { QuantityDelta = -2, Reason = "CYCLE_COUNT" }, ct);
        Assert.Equal(StockAdjustmentStatus.Applied, receipt.Status);
        Assert.Equal(StockAdjustmentStatus.Applied, correction.Status);
        var current = await inventory.GetStockAsync(command.StoreId, command.ProductId, ct);
        Assert.Equal((3, 0, 3, correction.Movement!.OccurredAtUtc), (current!.OnHand, current.Reserved, current.Available, current.UpdatedAt));
        Assert.Equal((0, 5), (receipt.Movement!.OnHandBefore, receipt.Movement.OnHandAfter));
        Assert.Equal((5, 3), (correction.Movement.OnHandBefore, correction.Movement.OnHandAfter));

        var movements = await db.InventoryMovements.AsNoTracking().ToListAsync(ct);
        var events = await db.OutboxEvents.AsNoTracking().ToListAsync(ct);
        Assert.Equal(2, movements.Count);
        Assert.Equal(2, events.Count);
        foreach (var movement in movements)
        {
            var envelope = Assert.Single(events, item => item.EventId == movement.EventId);
            Assert.Equal("inventory.adjusted", envelope.EventType);
            Assert.Equal(command.StoreId, envelope.AggregateId);
            Assert.Equal(command.ActorUserId, movement.ActorUserId);
            Assert.Equal(command.CorrelationId, movement.CorrelationId);
            using var json = JsonDocument.Parse(envelope.Payload);
            Assert.Equal(movement.Id, json.RootElement.GetProperty("movementId").GetGuid());
            Assert.Equal(movement.OnHandDelta, json.RootElement.GetProperty("quantityDelta").GetInt32());
        }
    });

    [Fact]
    public Task ConcurrentFirstReceiptsSerializeWithoutLosingUnits() => database.RunAsync(async (options, ct) =>
    {
        await using var db = new RetailFlowDbContext(options);
        var command = await SeedAsync(db, ct);
        var probes = new InventoryWriteProbe(InventoryWriteProbe.InitializeBalance, expectedAttempts: 2);
        using var provider = CreateProvider(db, probes);
        await using var first = provider.CreateAsyncScope();
        await using var second = provider.CreateAsyncScope();
        var adjustments = await Task.WhenAll(first.ServiceProvider.GetRequiredService<InventoryService>().ReceiveStockAsync(command, ct),
            second.ServiceProvider.GetRequiredService<InventoryService>().ReceiveStockAsync(
                command with { QuantityDelta = 7, CorrelationId = Guid.NewGuid() }, ct));

        Assert.Equal(2, probes.Attempts);
        Assert.All(adjustments, result => Assert.Equal(StockAdjustmentStatus.Applied, result.Status));
        var balance = await db.Inventory.SingleAsync(ct);
        Assert.Equal((command.StoreId, command.ProductId, 12, 0, 0),
            (balance.StoreId, balance.ProductId, balance.OnHand, balance.Reserved, balance.ReorderThreshold));
        var ledger = await db.InventoryMovements.OrderBy(movement => movement.OnHandBefore).ToListAsync(ct);
        Assert.Equal(2, ledger.Count);
        Assert.Equal(0, ledger[0].OnHandBefore);
        Assert.Equal(ledger[0].OnHandAfter, ledger[1].OnHandBefore);
        Assert.Equal(12, ledger[1].OnHandAfter);
        Assert.Equal(2, await db.OutboxEvents.CountAsync(ct));
    });

    [Fact]
    public Task LaterReceiptReusesTheExistingBalanceAndPreservesItsSettings() => database.RunAsync(async (options, ct) =>
    {
        await using var db = new RetailFlowDbContext(options);
        var command = await SeedAsync(db, ct);
        db.Inventory.Add(new InventoryBalance(command.StoreId, command.ProductId, DateTime.UtcNow,
            onHand: 8, reserved: 3, reorderThreshold: 4));
        await db.SaveChangesAsync(ct);
        var probes = new InventoryWriteProbe(InventoryWriteProbe.InitializeBalance, expectedAttempts: 1);
        using var provider = CreateProvider(db, probes);
        await using var scope = provider.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<InventoryService>();

        var result = await service.ReceiveStockAsync(command, ct);

        Assert.Equal(StockAdjustmentStatus.Applied, result.Status);
        Assert.Equal(0, probes.Attempts);
        var balance = await db.Inventory.AsNoTracking().SingleAsync(ct);
        Assert.Equal((13, 3, 4), (balance.OnHand, balance.Reserved, balance.ReorderThreshold));
        Assert.Equal((8, 13), (result.Movement!.OnHandBefore, result.Movement.OnHandAfter));
    });

    [Fact]
    public Task FirstPositiveCorrectionInitializesOnlyTheSelectedStore() => database.RunAsync(async (options, ct) =>
    {
        await using var db = new RetailFlowDbContext(options);
        var command = await SeedAsync(db, ct);
        var otherStore = new Store(Guid.NewGuid(), "OTHER", "Other Store", "Tampa", null, "US", DateTime.UtcNow);
        db.Stores.Add(otherStore);
        await db.SaveChangesAsync(ct);
        using var provider = CreateProvider(db);
        await using var scope = provider.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<InventoryService>();

        var result = await service.AdjustStockAsync(command with { Reason = "CYCLE_COUNT" }, ct);

        Assert.Equal(StockAdjustmentStatus.Applied, result.Status);
        Assert.Equal(InventoryMovementKind.Correction, result.Movement!.Kind);
        var balance = await db.Inventory.SingleAsync(ct);
        Assert.Equal((command.StoreId, command.ProductId, 5, 0), (balance.StoreId, balance.ProductId, balance.OnHand, balance.Reserved));
        var other = await service.GetStockAsync(otherStore.Id, command.ProductId, ct);
        Assert.Equal((0, (DateTime?)null), (other!.Available, other.UpdatedAt));
    });

    [Fact]
    public Task PreCommitFailureLeavesNoBalanceMovementOrOutbox() => database.RunAsync(async (options, ct) =>
    {
        await using var db = new RetailFlowDbContext(options);
        var command = await SeedAsync(db, ct);
        using var provider = CreateProvider(db, new FailBeforeCommit());
        await using var scope = provider.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<InventoryService>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.ReceiveStockAsync(command, ct));
        Assert.Equal("Injected failure before commit", error.Message);
        Assert.False(await db.Inventory.AnyAsync(ct));
        Assert.False(await db.InventoryMovements.AnyAsync(ct));
        Assert.False(await db.OutboxEvents.AnyAsync(ct));
    });

    [Theory]
    [InlineData(InventoryMovementKind.Receipt, 0, 0, 5)]
    [InlineData(InventoryMovementKind.Correction, 10, 3, -2)]
    public Task RetryingAfterLostCommitAcknowledgmentReturnsTheOriginalMovement(InventoryMovementKind kind, int initialOnHand,
        int reserved, int delta) => database.RunAsync(async (options, ct) =>
    {
        await using var db = new RetailFlowDbContext(options);
        var command = (await SeedAsync(db, ct)) with { QuantityDelta = delta };
        if (initialOnHand > 0)
        {
            db.Inventory.Add(new InventoryBalance(command.StoreId, command.ProductId, DateTime.UtcNow, initialOnHand, reserved));
            await db.SaveChangesAsync(ct);
        }

        var fault = new FailAfterCommit();
        using var provider = CreateProvider(db, fault);
        await using var scope = provider.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<InventoryService>();

        var result = kind == InventoryMovementKind.Receipt ? await service.ReceiveStockAsync(command, ct)
            : await service.AdjustStockAsync(command with { Reason = "CYCLE_COUNT" }, ct);

        Assert.True(fault.Injected);
        Assert.Equal(StockAdjustmentStatus.Applied, result.Status);
        var movement = await db.InventoryMovements.SingleAsync(ct);
        Assert.Equal(result.Movement!.Id, movement.Id);
        Assert.Equal(command.CorrelationId, movement.CorrelationId);
        Assert.Equal(kind, movement.Kind);
        Assert.Equal((initialOnHand, reserved, initialOnHand + delta, reserved),
            (movement.OnHandBefore, movement.ReservedBefore, movement.OnHandAfter, movement.ReservedAfter));
        Assert.Equal(movement.EventId, (await db.OutboxEvents.SingleAsync(ct)).EventId);
        var saved = await db.Inventory.AsNoTracking().SingleAsync(ct);
        Assert.Equal((movement.OnHandAfter, movement.ReservedAfter), (saved.OnHand, saved.Reserved));
    });

    [Theory]
    [InlineData(false, ReorderThresholdStatus.Applied)]
    [InlineData(true, ReorderThresholdStatus.UpdateConflict)]
    public Task ThresholdRecoveryPreservesASecondWriterAfterLostCommitAcknowledgment(bool superseded, ReorderThresholdStatus expected) =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var command = await SeedAsync(db, ct);
            db.Inventory.Add(new InventoryBalance(command.StoreId, command.ProductId, DateTime.UtcNow, 10, 3));
            await db.SaveChangesAsync(ct);

            using var secondProvider = CreateProvider(db);
            await using var second = secondProvider.CreateAsyncScope();
            var fault = new FailAfterCommit(async token =>
            {
                if (superseded)
                {
                    var writer = second.ServiceProvider.GetRequiredService<InventoryService>();
                    var status = await writer.SetReorderThresholdAsync(command.StoreId, command.ProductId, 7, token);
                    Assert.Equal(ReorderThresholdStatus.Applied, status);
                }
            });
            using var firstProvider = CreateProvider(db, fault);
            await using var first = firstProvider.CreateAsyncScope();
            var firstWriter = first.ServiceProvider.GetRequiredService<InventoryService>();
            var result = await firstWriter.SetReorderThresholdAsync(command.StoreId, command.ProductId, 5, ct);

            Assert.True(fault.Injected);
            var balance = await db.Inventory.AsNoTracking().SingleAsync(ct);
            Assert.Equal((10, 3, superseded ? 7 : 5), (balance.OnHand, balance.Reserved, balance.ReorderThreshold));
            Assert.Equal(expected, result);
            Assert.False(await db.InventoryMovements.AnyAsync(ct));
            Assert.False(await db.OutboxEvents.AnyAsync(ct));
        });

    [Fact]
    public Task ThresholdWriteRetriesAfterPostgreSqlExplicitlyAbortsCommit() => database.RunAsync(async (options, ct) =>
    {
        await using var db = new RetailFlowDbContext(options);
        var command = await SeedAsync(db, ct);
        db.Inventory.Add(new InventoryBalance(command.StoreId, command.ProductId, DateTime.UtcNow, 10, 3));
        await db.SaveChangesAsync(ct);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE SEQUENCE retailflow.test_threshold_commit_attempts;
            CREATE FUNCTION retailflow.test_abort_first_threshold_commit() RETURNS trigger LANGUAGE plpgsql AS $attempt$
            BEGIN
                IF nextval('retailflow.test_threshold_commit_attempts') = 1 THEN
                    RAISE EXCEPTION 'Injected serialization failure' USING ERRCODE = '40001';
                END IF;
                RETURN NEW;
            END;
            $attempt$;
            CREATE CONSTRAINT TRIGGER test_abort_first_threshold_commit AFTER UPDATE ON retailflow.inventory
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION retailflow.test_abort_first_threshold_commit();
            """, ct);
        using var provider = CreateProvider(db);
        await using var scope = provider.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<InventoryService>();
        var result = await service.SetReorderThresholdAsync(command.StoreId, command.ProductId, 5, ct);

        Assert.Equal(ReorderThresholdStatus.Applied, result);
        Assert.Equal(2L, await db.Database.SqlQueryRaw<long>("""
            SELECT last_value AS "Value" FROM retailflow.test_threshold_commit_attempts
            """).SingleAsync(ct));
        var saved = await db.Inventory.AsNoTracking().SingleAsync(ct);
        Assert.Equal((10, 3, 5), (saved.OnHand, saved.Reserved, saved.ReorderThreshold));
    });

    [Fact]
    public Task WritesReportMissingReferencesAndRejectDisabledStores() => database.RunAsync(async (options, ct) =>
    {
        await using var db = new RetailFlowDbContext(options);
        var command = await SeedAsync(db, ct);
        using var provider = CreateProvider(db);
        await using var scope = provider.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<InventoryService>();

        var missingStore = await service.ReceiveStockAsync(command with { StoreId = Guid.NewGuid() }, ct);
        Assert.Equal(StockAdjustmentStatus.StoreNotFound, missingStore.Status);
        var missingProduct = await service.ReceiveStockAsync(command with { ProductId = Guid.NewGuid() }, ct);
        Assert.Equal(StockAdjustmentStatus.ProductNotFound, missingProduct.Status);
        var store = await db.Stores.SingleAsync(ct);
        store.SetActive(false, DateTime.UtcNow);
        await db.SaveChangesAsync(ct);
        var disabled = await service.ReceiveStockAsync(command, ct);
        Assert.Equal(StockAdjustmentStatus.StoreInactive, disabled.Status);
        Assert.False(await db.Inventory.AnyAsync(ct));
    });

    private static async Task<StockAdjustment> SeedAsync(RetailFlowDbContext db, CancellationToken ct)
    {
        await db.Database.MigrateAsync(ct);
        var now = DateTime.UtcNow;
        var store = new Store(Guid.NewGuid(), "INV-TEST", "Inventory Test", "Tampa", null, "US", now);
        var product = new Product(Guid.NewGuid(), "SKU-01", "Product", null, 1m, now);
        var actor = new UserAccount
        {
            Id = Guid.NewGuid(),
            IdentityIssuer = "https://inventory-test.invalid",
            IdentitySubject = "test-manager",
            CreatedAt = now
        };
        db.AddRange(store, product, actor);
        await db.SaveChangesAsync(ct);
        return new StockAdjustment(store.Id, product.Id, actor.Id, Guid.NewGuid(), 5, "Counted stock");
    }

    private static ServiceProvider CreateProvider(RetailFlowDbContext db, IInterceptor? interceptor = null)
    {
        var services = new ServiceCollection();
        services.Configure<DatabaseOptions>(settings => settings.ConnectionString = db.Database.GetConnectionString()!);
        services.AddRetailFlowPersistence();
        if (interceptor is not null)
        {
            services.ConfigureDbContext<RetailFlowDbContext>(builder => builder.AddInterceptors(interceptor));
        }

        return services.BuildServiceProvider();
    }

    private sealed class FailBeforeCommit : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Injected failure before commit");
    }

    private sealed class FailAfterCommit(Func<CancellationToken, Task>? beforeFailure = null) : DbTransactionInterceptor
    {
        public bool Injected { get; private set; }

        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (!Injected)
            {
                Injected = true;
                if (beforeFailure is not null)
                {
                    await beforeFailure(cancellationToken);
                }

                throw new TimeoutException("Injected loss of commit acknowledgment");
            }
        }
    }
}
