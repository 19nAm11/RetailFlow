using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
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
public sealed class SalesAnalyticsCalculationTests(PostgreSqlTestDatabase database)
{
    [Fact]
    public Task TotalsUseLifecycleWindowsStoreScopeAndHistoricalLinePrices() =>
        database.RunAsync(async (options, ct) =>
        {
            var from = DateTime.UtcNow.Date.AddDays(2);
            var to = from.AddMinutes(5);
            var initial = from.AddDays(-1);
            var clock = new DatabaseClock();
            var timed = new DbContextOptionsBuilder<RetailFlowDbContext>(options).AddInterceptors(clock).Options;
            await using var db = new RetailFlowDbContext(timed);
            await db.Database.MigrateAsync(ct);

            var north = new Store(Guid.NewGuid(), "SALES-NORTH", "North", "Tampa", "FL", "US", initial);
            var south = new Store(Guid.NewGuid(), "SALES-SOUTH", "South", "Tampa", "FL", "US", initial);
            var main = new Product(Guid.NewGuid(), "SALES-MAIN", "Main", null, 12.34m, initial);
            var extra = new Product(Guid.NewGuid(), "SALES-EXTRA", "Extra", null, 0.10m, initial);
            var actor = new UserAccount
            {
                Id = Guid.NewGuid(),
                IdentityIssuer = "https://identity.invalid",
                IdentitySubject = "sales-fixture",
                CreatedAt = initial
            };
            db.AddRange(north, south, main, extra, actor, new InventoryBalance(north.Id, main.Id, initial, onHand: 100),
                new InventoryBalance(north.Id, extra.Id, initial, onHand: 100), new InventoryBalance(south.Id, main.Id, initial, onHand: 100));
            await db.SaveChangesAsync(ct);

            var creation = new PostgresOrderCreation(new IdempotencyExecutor(timed), Options.Create(new OperationalOptions()));
            var closure = new PostgresOrderClosure(db, timed);
            var expired = await CreateAsync(from.AddMinutes(-15), north.Id, (main.Id, 1));
            var completed = await CreateAsync(from.AddMinutes(-2), north.Id, (main.Id, 2), (extra.Id, 3));
            main.SetUnitPrice(99m, from.AddMinutes(-1));
            await db.SaveChangesAsync(ct);

            clock.UtcNow = from;
            Assert.Equal(OrderClosureOutcome.Closed, await closure.ConfirmAsync(actor.Id, north.Id, completed, Guid.NewGuid(), ct));
            Assert.Equal(OrderClosureOutcome.Closed, await closure.ExpireAsync(new OrderExpiryCandidate(expired, north.Id, from), ct));
            var cancelled = await CreateAsync(from, north.Id, (main.Id, 3));
            await CreateAsync(from.AddMinutes(1), north.Id, (main.Id, 4));
            clock.UtcNow = from.AddMinutes(2);
            Assert.Equal(OrderClosureOutcome.Closed, await closure.CancelAsync(actor.Id, north.Id, cancelled, Guid.NewGuid(), ct));

            var otherStore = await CreateAsync(from.AddMinutes(3), south.Id, (main.Id, 6));
            Assert.Equal(OrderClosureOutcome.Closed, await closure.ConfirmAsync(actor.Id, south.Id, otherStore, Guid.NewGuid(), ct));
            main.SetUnitPrice(0m, to.AddMinutes(-1));
            await db.SaveChangesAsync(ct);
            var atEnd = await CreateAsync(to, north.Id, (main.Id, 2));
            Assert.Equal(OrderClosureOutcome.Closed, await closure.ConfirmAsync(actor.Id, north.Id, atEnd, Guid.NewGuid(), ct));

            var queries = new SalesAnalyticsQueries(db);
            var offset = TimeSpan.FromHours(-5);
            Assert.Equal(new SalesAnalyticsTotals(2, 0, 0m, 0, 0, 0, 6, 0),
                await queries.SummarizeAsync([north.Id], from.AddMinutes(-15), from, ct));
            Assert.Equal(new SalesAnalyticsTotals(2, 1, 24.98m, 5, 1, 1, 7, 4),
                await queries.SummarizeAsync([north.Id, north.Id], new DateTimeOffset(from).ToOffset(offset), new DateTimeOffset(to).ToOffset(offset), ct));
            Assert.Equal(new SalesAnalyticsTotals(3, 2, 618.98m, 11, 1, 1, 13, 4),
                await queries.SummarizeAsync([north.Id, south.Id], from, to, ct));
            Assert.Equal(new SalesAnalyticsTotals(1, 1, 0m, 2, 0, 0, 2, 0),
                await queries.SummarizeAsync([north.Id], to, to.AddMinutes(1), ct));
            Assert.Equal(new SalesAnalyticsTotals(0, 0, 0m, 0, 0, 0, 0, 0),
                await queries.SummarizeAsync([north.Id], to.AddMinutes(1), to.AddMinutes(2), ct));
            await Assert.ThrowsAsync<ArgumentException>(() => queries.SummarizeAsync([north.Id], from.AddTicks(1), to, ct));
            await Assert.ThrowsAsync<ArgumentException>(() => queries.SummarizeAsync([north.Id], from, to.AddTicks(1), ct));

            async Task<Guid> CreateAsync(DateTime at, Guid store, params (Guid ProductId, int Quantity)[] lines)
            {
                clock.UtcNow = at;
                var result = await creation.CreateAsync(actor.Id, store, Guid.NewGuid().ToString("N"), lines, Guid.NewGuid(), ct);
                return Assert.IsType<Guid>(result.Response?.OrderId);
            }
        });
}
