using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Infrastructure.Persistence.Entities;
using Xunit;
using Xunit.Abstractions;
using static RetailFlow.IntegrationTests.ReservationLedger;

namespace RetailFlow.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
[Trait("Category", "PostgreSql")]
public sealed class OrderReservationContentionTests(PostgreSqlTestDatabase database, ITestOutputHelper output)
{
    private const int OrderCount = 240;
    private const int ConcurrentOrders = 32;
    private const int ExistingQuantity = 4;
    private static readonly Guid ProductA = new("00000000-0000-0000-0000-000000000001");
    private static readonly Guid ProductB = new("00000000-0000-0000-0000-000000000002");
    private static readonly Guid ProductC = new("00000000-0000-0000-0000-000000000003");

    [Theory]
    [InlineData("single")]
    [InlineData("mixed")]
    [InlineData("reversed")]
    public Task HundredsOfOrdersCompeteForLimitedStock(string scenario) => database.RunAsync(async (options, ct) =>
    {
        await using var db = new RetailFlowDbContext(options);
        Stock[] stock = scenario == "single"
            ? [new(ProductA, "A", 41)]
            : [new(ProductA, "A", 70), new(ProductB, "B", 70), new(ProductC, "C", 35)];
        (Guid ProductId, int Quantity)[][] carts = scenario switch
        {
            "single" => [[(ProductA, 1)]],
            "mixed" => [[(ProductC, 1), (ProductA, 2)], [(ProductB, 3), (ProductC, 2)],
                [(ProductC, 3), (ProductB, 1), (ProductA, 1)], [(ProductA, 3), (ProductC, 4), (ProductB, 2)]],
            "reversed" => [[(ProductA, 1), (ProductB, 2), (ProductC, 1)], [(ProductC, 1), (ProductB, 2), (ProductA, 1)]],
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        var (storeId, actorId) = await SeedAsync(db, stock, ct);
        var requests = Enumerable.Range(0, OrderCount)
            .Select(index => new OrderRequest($"contender-{index}", Guid.NewGuid(), carts[index % carts.Length])).ToArray();
        var prior = new OrderRequest("existing-hold", Guid.NewGuid(), stock.Select(sku => (sku.ProductId, ExistingQuantity)).ToArray());

        var connectionString = new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString())
        {
            Pooling = true,
            MaxPoolSize = ConcurrentOrders
        }.ConnectionString;
        var concurrentOptions = new DbContextOptionsBuilder<RetailFlowDbContext>(options);
        concurrentOptions.UseRetailFlowPostgres(connectionString);
        using var poolConnection = new NpgsqlConnection(connectionString);
        Attempt existing;
        Attempt[] attempts;
        try
        {
            var service = new PostgresOrderCreation(new IdempotencyExecutor(concurrentOptions.Options), Options.Create(new OperationalOptions()));
            existing = await SubmitAsync(service, actorId, storeId, prior, ct);
            Assert.NotNull(existing.OrderId);
            attempts = await RunContendersAsync(db, service, actorId, storeId, requests, scenario == "reversed", ct);
        }
        finally
        {
            NpgsqlConnection.ClearPool(poolConnection);
        }

        var winners = attempts.Where(attempt => attempt.OrderId.HasValue).ToArray();
        var failures = attempts.Where(attempt => !attempt.OrderId.HasValue).ToArray();
        var bottleneck = stock[^1];
        Assert.Equal(OrderCount, winners.Length + failures.Length);
        Assert.NotEmpty(failures);
        if (scenario == "mixed")
        {
            Assert.InRange(winners.Length, 8, 31);
        }
        else
        {
            Assert.Equal(bottleneck.OnHand - ExistingQuantity, winners.Length);
        }

        Assert.All(failures, failure => Assert.Equal(bottleneck.ProductId, failure.UnavailableProduct));
        var committed = winners.Prepend(existing).Select(row => new Winner(storeId, row.OrderId!.Value,
            row.Request.Key, row.Request.CorrelationId, row.Request.Lines)).ToArray();
        var balances = await AssertCommittedEffectsAsync(db, actorId, new Dictionary<Guid, Stock[]> { [storeId] = stock }, committed, ct);
        Assert.Equal(0, balances.Single(balance => balance.ProductId == bottleneck.ProductId).Available);
        var totals = stock.Select(sku =>
        {
            var balance = balances.Single(row => row.ProductId == sku.ProductId);
            return $"{sku.Sku}={balance.OnHand}/{balance.Reserved}/{balance.Available}";
        });
        output.WriteLine("scenario={0}, requests={1}, blocked_at_start={2}, committed={3}, unavailable={4}, failed_sku={5}, on_hand/reserved/available={6}",
            scenario, OrderCount, ConcurrentOrders, winners.Length, failures.Length, bottleneck.Sku, string.Join(" ", totals));

    });

    private static async Task<Attempt[]> RunContendersAsync(RetailFlowDbContext db, PostgresOrderCreation service,
        Guid actorId, Guid storeId, OrderRequest[] requests, bool verifyFirstLock, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct);
        await using var barrier = await connection.BeginTransactionAsync(ct);
        await using var blocker = new NpgsqlCommand("""
            SELECT count(*) FROM (
                SELECT 1 FROM retailflow.inventory
                WHERE store_id = $1 AND (NOT $2 OR product_id = $3)
                ORDER BY product_id FOR NO KEY UPDATE
            ) AS held_inventory
            """, connection, barrier);
        blocker.Parameters.AddWithValue(storeId);
        blocker.Parameters.AddWithValue(verifyFirstLock);
        blocker.Parameters.AddWithValue(ProductA);
        Assert.True((long?)await blocker.ExecuteScalarAsync(ct) > 0);

        var attempts = new Attempt[requests.Length];
        var processing = Parallel.ForEachAsync(Enumerable.Range(0, requests.Length),
            new ParallelOptions { MaxDegreeOfParallelism = ConcurrentOrders, CancellationToken = ct }, async (index, token) =>
            {
                attempts[index] = await SubmitAsync(service, actorId, storeId, requests[index], token);
            });
        try
        {
            await PostgreSqlTestDatabase.WaitForBlockedStatementsAsync(db, "UPDATE retailflow.inventory", ct, minimumCount: ConcurrentOrders);
            Assert.False(processing.IsCompleted);
            if (verifyFirstLock)
            {
                // All requests must wait on A before taking a lock on B or C, even with reversed input.
                await using var probe = new NpgsqlCommand("""
                    SELECT count(*) FROM (
                        SELECT 1 FROM retailflow.inventory WHERE store_id = $1 AND product_id <> $2
                        ORDER BY product_id FOR NO KEY UPDATE NOWAIT
                    ) AS unlocked_inventory
                    """, connection, barrier);
                probe.Parameters.AddWithValue(storeId);
                probe.Parameters.AddWithValue(ProductA);
                Assert.Equal(2L, await probe.ExecuteScalarAsync(ct));
            }
        }
        finally
        {
            await barrier.RollbackAsync(ct);
            await processing;
        }

        return attempts;
    }

    private static async Task<Attempt> SubmitAsync(PostgresOrderCreation service, Guid actorId, Guid storeId, OrderRequest request,
        CancellationToken ct)
    {
        try
        {
            var result = await service.CreateAsync(actorId, storeId, request.Key, request.Lines, request.CorrelationId, ct);
            Assert.Equal(IdempotencyOutcome.Executed, result.Outcome);
            Assert.Equal(201, result.Response?.StatusCode);
            return new Attempt(request, Assert.IsType<Guid>(result.Response?.OrderId));
        }
        catch (OrderStockUnavailableException failure)
        {
            return new Attempt(request, UnavailableProduct: failure.ProductId);
        }
    }

    private static async Task<(Guid StoreId, Guid ActorId)> SeedAsync(RetailFlowDbContext db, Stock[] stock, CancellationToken ct)
    {
        await db.Database.MigrateAsync(ct);
        var seededAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var store = new Store(Guid.NewGuid(), "STOCK-RACE", "Stock Race Store", "Tampa", "FL", "US", seededAt);
        var actor = new UserAccount
        {
            Id = Guid.NewGuid(),
            IdentityIssuer = "https://identity.invalid",
            IdentitySubject = "stock-race",
            CreatedAt = seededAt
        };
        db.AddRange(store, actor);
        foreach (var sku in stock)
        {
            db.Products.Add(new Product(sku.ProductId, sku.Sku, $"Product {sku.Sku}", null, 1m, seededAt));
            db.Inventory.Add(new InventoryBalance(store.Id, sku.ProductId, seededAt, onHand: sku.OnHand, reorderThreshold: ReorderThreshold));
        }

        await db.SaveChangesAsync(ct);
        return (store.Id, actor.Id);
    }

    private sealed record OrderRequest(string Key, Guid CorrelationId, (Guid ProductId, int Quantity)[] Lines);
    private sealed record Attempt(OrderRequest Request, Guid? OrderId = null, Guid? UnavailableProduct = null);
}
