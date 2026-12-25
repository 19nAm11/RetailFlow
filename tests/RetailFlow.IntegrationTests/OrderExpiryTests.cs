using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using RetailFlow.Application.Events;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Infrastructure.Persistence.Entities;
using RetailFlow.Worker;
using RetailFlow.Infrastructure.Observability;
using Xunit;

namespace RetailFlow.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
[Trait("Category", "PostgreSql")]
public sealed partial class OrderExpiryTests(PostgreSqlTestDatabase database, Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly DateTime Deadline = new(2040, 1, 1, 0, 15, 0, DateTimeKind.Utc);
    private static readonly DateTime CreatedAt = Deadline.AddMinutes(-15);
    private static readonly Guid FirstProduct = new("00000000-0000-0000-0000-000000000001");
    private static readonly Guid SecondProduct = new("00000000-0000-0000-0000-000000000002");

    [Fact]
    public Task ExpiryUsesDatabaseTimeAndReleasesOnlyTheDueOrdersStock() => database.RunAsync(async (options, ct) =>
    {
        await using var db = new RetailFlowDbContext(options);
        var seeded = await SeedAsync(db, ct, Deadline, Deadline.AddMinutes(1));
        var store = await db.Stores.SingleAsync(ct);
        store.SetActive(false, Deadline.AddMinutes(-1));
        await db.SaveChangesAsync(ct);

        var clock = new DatabaseClock { UtcNow = Deadline.AddTicks(-10) };
        var timedOptions = new DbContextOptionsBuilder<RetailFlowDbContext>(options).AddInterceptors(clock).Options;
        await using var readDb = new RetailFlowDbContext(timedOptions);
        var closure = new PostgresOrderClosure(readDb, timedOptions);
        Assert.Empty(await closure.FindDueOrdersAsync(null, 10, ct));
        Assert.Equal(OrderClosureOutcome.NotDue, await closure.ExpireAsync(seeded[0], ct));
        Assert.Equal(new[] { 4, 6 }, await ReadReservedAsync(db, ct));

        clock.UtcNow = Deadline;
        var due = Assert.Single(await closure.FindDueOrdersAsync(null, 10, ct));
        Assert.Equal(seeded[0], due);
        Assert.Equal(OrderClosureOutcome.Closed, await closure.ExpireAsync(due, ct));
        Assert.Equal(OrderClosureOutcome.Closed, await closure.ExpireAsync(due, ct));
        Assert.Empty(await closure.FindDueOrdersAsync(null, 10, ct));
        Assert.Equal(new[] { 2, 3 }, await ReadReservedAsync(db, ct));
        Assert.Equal(new[] { 10, 10 }, await db.Inventory.OrderBy(row => row.ProductId).Select(row => row.OnHand).ToArrayAsync(ct));

        var order = await db.Orders.AsNoTracking().SingleAsync(row => row.Id == due.OrderId, ct);
        Assert.Equal((OrderStatus.Expired, (DateTime?)Deadline, (Guid?)null), (order.Status, order.ClosedAtUtc, order.ClosedByUserId));
        var reservations = await db.StockReservations.AsNoTracking().ToListAsync(ct);
        Assert.Equal(4, reservations.Count);
        Assert.All(reservations.Where(row => row.OrderId == due.OrderId),
            row => Assert.Equal((StockReservationState.Released, (DateTime?)Deadline), (row.State, row.ClosedAtUtc)));
        Assert.All(reservations.Where(row => row.OrderId == seeded[1].OrderId),
            row => Assert.Equal(StockReservationState.Active, row.State));

        var message = await db.OutboxEvents.AsNoTracking().SingleAsync(ct);
        Assert.Equal((OrderExpired.EventType, due.OrderId, due.StoreId, Deadline),
            (message.EventType, message.OrderId, message.StoreId, message.CreatedAtUtc));
        var payload = JsonSerializer.Deserialize<OrderExpired>(message.Payload, JsonSerializerOptions.Web);
        Assert.NotNull(payload);
        Assert.NotEqual(Guid.Empty, payload.CorrelationId);
        Assert.Equal(new OrderExpired(due.OrderId, due.StoreId, payload.CorrelationId, Deadline), payload);
        var movements = await db.InventoryMovements.AsNoTracking().OrderBy(row => row.ProductId).ToListAsync(ct);
        Assert.Equal(new[] { (10, 10, 4, 2), (10, 10, 6, 3) },
            movements.Select(row => (row.OnHandBefore, row.OnHandAfter, row.ReservedBefore, row.ReservedAfter)));
        Assert.All(movements, row => Assert.Equal(
            (InventoryMovementKind.Release, "order-expiry", (Guid?)null, (Guid?)message.EventId, payload.CorrelationId, Deadline),
            (row.Kind, row.WorkerName, row.ActorUserId, row.EventId, row.CorrelationId, row.OccurredAtUtc)));
    });

    [Fact]
    public Task HostedExpiryPollsBoundedPagesAndRetriesAFailedOrder() => database.RunAsync(async (options, ct) =>
    {
        await using var db = new RetailFlowDbContext(options);
        var due = await SeedAsync(db, ct, Deadline, Deadline);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION retailflow.fail_test_expiry() RETURNS trigger LANGUAGE plpgsql AS $test$
            BEGIN
                IF NEW.order_id = (SELECT id FROM retailflow.orders ORDER BY expires_at, id LIMIT 1)
                    AND EXISTS (SELECT 1 FROM retailflow.orders WHERE id = NEW.order_id AND status = 'expired')
                    AND (SELECT count(*) FROM retailflow.inventory_movements WHERE event_id = NEW.event_id) = 2 THEN
                    RAISE EXCEPTION 'Injected expiry commit failure' USING ERRCODE = '23514';
                END IF;
                RETURN NEW;
            END;
            $test$;
            CREATE CONSTRAINT TRIGGER tr_fail_test_expiry
                AFTER INSERT ON retailflow.outbox_events DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW WHEN (NEW.event_type = 'order.expired') EXECUTE FUNCTION retailflow.fail_test_expiry();
            """, ct);

        var clock = new DatabaseClock { UtcNow = Deadline };
        using var metrics = new MessagingMetricProbe();
        using var host = CreateExpiryHost(db, clock);
        var timedOptions = new DbContextOptionsBuilder<RetailFlowDbContext>(options).AddInterceptors(clock).Options;
        await using var readDb = new RetailFlowDbContext(timedOptions);
        var closure = new PostgresOrderClosure(readDb, timedOptions);
        var firstPage = Assert.Single(await closure.FindDueOrdersAsync(null, 1, ct));
        Assert.Equal(due[0], firstPage);
        Assert.Equal(due[1], Assert.Single(await closure.FindDueOrdersAsync(firstPage, 1, ct)));

        await host.StartAsync(ct);
        try
        {
            await WaitForExpiryAsync(db, due[1].OrderId, ct);
            Assert.True(metrics.Last("retailflow.job.duration", ("job", "orders.expire")) >= 0);
            var capture = host.Services.GetRequiredService<OperationalCapture>();
            capture.AssertAbsent("Injected expiry commit failure", "tr_fail_test_expiry");
            Assert.Contains(capture.Records, row => row.GetProperty("Event").GetString() == "OrderExpiryFailed" &&
                row.GetProperty("ServiceName").GetString() == "RetailFlow.Worker" &&
                row.GetProperty("Operation").GetString() == "ExpireOrders" &&
                row.GetProperty("OrderId").GetGuid() == due[0].OrderId &&
                row.GetProperty("FailureType").GetString() == "Database" && row.GetProperty("Retryable").GetBoolean());
            Assert.Equal(new[] { 2, 3 }, await ReadReservedAsync(db, ct));
            Assert.False(await db.OutboxEvents.AnyAsync(row => row.OrderId == due[0].OrderId, ct));
            Assert.False(await db.InventoryMovements.AnyAsync(row => row.OrderId == due[0].OrderId, ct));
            Assert.Equal(OrderStatus.Reserved, await db.Orders.Where(row => row.Id == due[0].OrderId)
                .Select(row => row.Status).SingleAsync(ct));

            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER tr_fail_test_expiry ON retailflow.outbox_events", ct);
            await WaitForExpiryAsync(db, due[0].OrderId, ct);

        }
        finally
        {
            await host.StopAsync();
        }

        Assert.Equal(new[] { 0, 0 }, await ReadReservedAsync(db, ct));
        Assert.Equal(2, await db.OutboxEvents.CountAsync(row => row.EventType == OrderExpired.EventType, ct));
        Assert.Equal(4, await db.InventoryMovements.CountAsync(row => row.Kind == InventoryMovementKind.Release, ct));
    });

    [Fact]
    public Task HostedExpiryRevisitsASkippedOrderBeforeNewlyDueOrders() => database.RunAsync(async (options, ct) =>
    {
        await using var db = new RetailFlowDbContext(options);
        var due = await SeedAsync(db, ct, Deadline, Deadline.AddMinutes(1), Deadline.AddMinutes(2));
        var clock = new DatabaseClock { UtcNow = Deadline };
        var scans = new ExpiryScanClock(clock);
        using var host = CreateExpiryHost(db, clock, scans);

        await using var blocker = new NpgsqlConnection(db.Database.GetConnectionString());
        await blocker.OpenAsync(ct);
        await using var transaction = await blocker.BeginTransactionAsync(ct);
        await using var hold = new NpgsqlCommand("SELECT id FROM retailflow.orders WHERE id = $1 FOR NO KEY UPDATE", blocker, transaction);
        hold.Parameters.AddWithValue(due[0].OrderId);
        Assert.Equal(due[0].OrderId, await hold.ExecuteScalarAsync(ct));

        await host.StartAsync(ct);
        try
        {
            await scans.SecondPage.WaitAsync(ct);
            Assert.Equal(OrderStatus.Reserved, await db.Orders.Where(order => order.Id == due[0].OrderId).Select(order => order.Status).SingleAsync(ct));
            await transaction.CommitAsync(ct);
            scans.AllowSecondPage();

            foreach (var candidate in due)
            {
                await WaitForExpiryAsync(db, candidate.OrderId, ct);
            }
        }
        finally
        {
            scans.AllowSecondPage();
            await host.StopAsync();
        }

        var closures = await db.Orders.Select(order => new { order.Id, order.ClosedAtUtc })
            .ToDictionaryAsync(order => order.Id, order => order.ClosedAtUtc, ct);
        Assert.True(closures[due[0].OrderId] < closures[due[1].OrderId], "The skipped order should be revisited before newer deadlines.");
        Assert.Equal(new[] { 0, 0 }, await ReadReservedAsync(db, ct));
        Assert.Equal(3, await db.OutboxEvents.CountAsync(row => row.EventType == OrderExpired.EventType, ct));
        Assert.Equal(6, await db.InventoryMovements.CountAsync(row => row.Kind == InventoryMovementKind.Release, ct));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ConcurrentExpirySkipsAClaimedOrderAndCanRecoverAfterCancellation(bool cancelClaim) => database.RunAsync(async (options, ct) =>
    {
        await using var db = new RetailFlowDbContext(options);
        var due = Assert.Single(await SeedAsync(db, ct, Deadline));
        var clock = new DatabaseClock { UtcNow = Deadline };
        var timedOptions = new DbContextOptionsBuilder<RetailFlowDbContext>(options).AddInterceptors(clock).Options;
        await using var firstDb = new RetailFlowDbContext(timedOptions);
        await using var secondDb = new RetailFlowDbContext(timedOptions);
        var first = new PostgresOrderClosure(firstDb, timedOptions);
        var second = new PostgresOrderClosure(secondDb, timedOptions);

        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct);
        await using var blocker = await connection.BeginTransactionAsync(ct);
        await using var command = new NpgsqlCommand("""
            SELECT count(*) FROM (
                SELECT 1 FROM retailflow.inventory WHERE product_id = $1 FOR NO KEY UPDATE
            ) AS locked_balance
            """, connection, blocker);
        command.Parameters.AddWithValue(FirstProduct);
        Assert.Equal(1L, await command.ExecuteScalarAsync(ct));

        using var claimant = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var attempt = first.ExpireAsync(due, claimant.Token);
        try
        {
            await PostgreSqlTestDatabase.WaitForBlockedStatementsAsync(db, "SELECT * FROM retailflow.inventory", ct);
            Assert.Equal(OrderClosureOutcome.NotFound, await second.ExpireAsync(due, ct));
            if (cancelClaim)
            {
                await claimant.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attempt);
                Assert.Equal(new[] { 2, 3 }, await ReadReservedAsync(db, ct));
                Assert.False(await db.OutboxEvents.AnyAsync(ct));
            }
        }
        finally
        {
            await blocker.RollbackAsync(ct);
        }

        if (!cancelClaim)
        {
            Assert.Equal(OrderClosureOutcome.Closed, await attempt);
        }

        Assert.Equal(OrderClosureOutcome.Closed, await second.ExpireAsync(due, ct));
        Assert.Equal(new[] { 0, 0 }, await ReadReservedAsync(db, ct));
        Assert.Equal(1, await db.OutboxEvents.CountAsync(ct));
        Assert.Equal(2, await db.InventoryMovements.CountAsync(ct));
    });

    [Fact]
    public Task HostedExpiryKeepsProcessingWhenAnEventCannotBeSerialized() => database.RunAsync(async (options, ct) =>
    {
        await using var db = new RetailFlowDbContext(options);
        var due = await SeedAsync(db, ct, Deadline, Deadline);
        var rejectFirst = 1;
        var json = new RejectEventPayload<OrderExpired>(IntegrationEventJsonContext.Default.OrderExpired,
            expired => expired.OrderId == due[0].OrderId && Volatile.Read(ref rejectFirst) == 1).CreateContext();
        using var host = BuildExpiryHost(db, json, false, new DatabaseClock { UtcNow = Deadline });
        await host.StartAsync(ct);
        try
        {
            await WaitForExpiryAsync(db, due[1].OrderId, ct);
            Assert.Equal(OrderStatus.Reserved, await db.Orders.Where(row => row.Id == due[0].OrderId).Select(row => row.Status).SingleAsync(ct));
            Assert.Equal(new[] { 2, 3 }, await ReadReservedAsync(db, ct));
            Assert.False(await db.OrderEvents.AnyAsync(row => row.OrderId == due[0].OrderId, ct));
            Assert.False(await db.OutboxEvents.AnyAsync(row => row.OrderId == due[0].OrderId, ct));
            Assert.False(await db.InventoryMovements.AnyAsync(row => row.OrderId == due[0].OrderId, ct));

            Volatile.Write(ref rejectFirst, 0);
            await WaitForExpiryAsync(db, due[0].OrderId, ct);

            Assert.Equal(new[] { 0, 0 }, await ReadReservedAsync(db, ct));
            Assert.Equal(2, await db.OutboxEvents.CountAsync(row => row.EventType == OrderExpired.EventType, ct));
        }
        finally
        {
            await host.StopAsync();
        }
    });

    [Fact]
    public Task RestartedExpiryHostsReleaseMissedOrderOnce() => database.RunAsync(async (options, ct) =>
    {
        await using var db = new RetailFlowDbContext(options);
        var due = Assert.Single(await SeedAsync(db, ct, Deadline));
        var clock = new DatabaseClock { UtcNow = Deadline.AddSeconds(-1) };
        using (var original = CreateExpiryHost(db, clock))
        {
            await original.StartAsync(ct);
            await original.StopAsync(ct);
        }
        clock.UtcNow = Deadline.AddMinutes(3);
        var timed = new DbContextOptionsBuilder<RetailFlowDbContext>(options).AddInterceptors(clock).Options;
        await using var reads = new RetailFlowDbContext(timed);
        var closure = new PostgresOrderClosure(reads, timed);
        var actor = await db.UserAccounts.Select(u => u.Id).SingleAsync(ct);
        Assert.Equal(OrderClosureOutcome.DeadlineReached, await closure.ConfirmAsync(actor, due.StoreId, due.OrderId, Guid.NewGuid(), ct));
        Assert.Equal(OrderClosureOutcome.DeadlineReached, await closure.CancelAsync(actor, due.StoreId, due.OrderId, Guid.NewGuid(), ct));
        Assert.Equal(new[] { 2, 3 }, await ReadReservedAsync(db, ct));
        Assert.False(await db.OutboxEvents.AnyAsync(ct));

        using var first = CreateExpiryHost(db, clock);
        using var second = CreateExpiryHost(db, clock);
        await Task.WhenAll(first.StartAsync(ct), second.StartAsync(ct));
        try
        {
            await WaitForExpiryAsync(db, due.OrderId, ct);
        }
        finally
        {
            await Task.WhenAll(first.StopAsync(), second.StopAsync());
        }
        Assert.Equal(new[] { 0, 0 }, await ReadReservedAsync(db, ct));
        Assert.Equal(2, await db.InventoryMovements.CountAsync(ct));
        Assert.Equal(OrderExpired.EventType, (await db.OutboxEvents.SingleAsync(ct)).EventType);
        Assert.Equal(1, await db.OrderEvents.CountAsync(ct));
    });

    [Fact]
    public Task HundredSimultaneousExpirationsReleaseStockWithinOneMinute() => database.RunAsync(async (options, ct) =>
    {
        await using var db = new RetailFlowDbContext(options);
        await db.Database.MigrateAsync(ct);
        var deadline = (await ReadClockAsync()).AddSeconds(6);
        var orders = await SeedOrdersAsync(db, ct, deadline.AddMinutes(-15), Enumerable.Repeat(deadline, 100).ToArray());
        using var host = BuildExpiryHost(db, IntegrationEventJsonContext.Default, true);
        var seen = new Dictionary<Guid, DateTime>();
        await host.StartAsync(ct);
        try
        {
            Assert.True(await ReadClockAsync() < deadline, "Fixture startup missed the common deadline.");
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            do
            {
                // A single PostgreSQL snapshot avoids comparing different commits during the sweep.
                var released = await db.Database.SqlQueryRaw<Guid>("""
                    SELECT o.id AS "Value" FROM retailflow.orders o
                    WHERE o.status = 'expired' AND o.closed_at >= o.expires_at
                      AND (SELECT count(*) FROM retailflow.inventory_movements m WHERE m.order_id = o.id) = 2
                      AND NOT EXISTS (
                          SELECT 1 FROM retailflow.inventory i WHERE i.reserved <> (
                              SELECT coalesce(sum(li.quantity), 0) FROM retailflow.order_items li
                              JOIN retailflow.orders p ON p.id = li.order_id
                              WHERE p.status = 'pending' AND li.product_id = i.product_id AND li.store_id = i.store_id))
                    """).ToListAsync(ct);
                var now = await ReadClockAsync();
                foreach (var id in released)
                {
                    seen.TryAdd(id, now);
                }
                Assert.True(now <= deadline.AddMinutes(1), $"Only {seen.Count} releases observed by {now:O}.");
            } while (seen.Count < orders.Length && await timer.WaitForNextTickAsync(ct));
        }
        finally
        {
            await host.StopAsync();
        }
        Assert.Equal(orders.Select(o => o.OrderId).Order(), seen.Keys.Order());
        Assert.Equal(new[] { 0, 0 }, await ReadReservedAsync(db, ct));
        Assert.Equal(new[] { 300, 300 }, await db.Inventory.Select(row => row.OnHand).ToArrayAsync(ct));
        var reservations = await db.StockReservations.AsNoTracking().ToListAsync(ct);
        Assert.Equal(200, reservations.Count);
        Assert.All(reservations, r => Assert.Equal(StockReservationState.Released, r.State));
        var expired = await db.OutboxEvents.Where(e => e.EventType == OrderExpired.EventType).Select(e => e.OrderId).ToListAsync(ct);
        Assert.Equal(orders.Select(o => (Guid?)o.OrderId).Order(), expired.Order());
        output.WriteLine(JsonSerializer.Serialize(new { deadline, firstObservedUtc = seen }));

        Task<DateTime> ReadClockAsync() =>
            db.Database.SqlQueryRaw<DateTime>("SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);
    }, testTimeout: TimeSpan.FromSeconds(100));

    private static IHost CreateExpiryHost(RetailFlowDbContext db, params IInterceptor[] interceptors) =>
        BuildExpiryHost(db, IntegrationEventJsonContext.Default, false, interceptors);

    private static IHost BuildExpiryHost(RetailFlowDbContext db, IntegrationEventJsonContext eventJson,
        bool useDefaults, params IInterceptor[] interceptors)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = db.Database.GetConnectionString(),
            ["Messaging:ConnectionUri"] = "amqp://broker.invalid"
        });
        if (!useDefaults)
        {
            builder.Configuration["Operations:ExpiryPollIntervalSeconds"] = "1";
            builder.Configuration["Operations:ExpiryBatchSize"] = "1";
        }
        builder.Services.AddRetailFlowWorkerOptions(builder.Configuration);
        builder.Services.AddRetailFlowPersistence();
        builder.Services.AddSingleton(eventJson);
        builder.Services.ConfigureDbContext<RetailFlowDbContext>(configured => configured.AddInterceptors(interceptors));
        MessagingMetrics.AddTo(builder.Services);
        builder.Services.AddHostedService<OrderExpiryWorker>();
        var capture = new OperationalCapture(LogService.Worker);
        builder.Services.AddSingleton(capture);
        builder.Logging.AddProvider(capture);
        return builder.Build();
    }

    private static async Task<OrderExpiryCandidate[]> SeedAsync(RetailFlowDbContext db, CancellationToken ct, params DateTime[] deadlines)
    {
        await db.Database.MigrateAsync(ct);
        return await SeedOrdersAsync(db, ct, CreatedAt, deadlines);
    }

    private static async Task<OrderExpiryCandidate[]> SeedOrdersAsync(RetailFlowDbContext db, CancellationToken ct,
        DateTime created, DateTime[] deadlines)
    {
        var store = new Store(Guid.NewGuid(), "EXPIRY", "Expiry Test Store", "Tampa", "FL", "US", created);
        var actor = new UserAccount
        {
            Id = Guid.NewGuid(),
            IdentityIssuer = "https://identity.invalid",
            IdentitySubject = "expiry-test",
            CreatedAt = created
        };
        var stock = Math.Max(10, 3 * deadlines.Length);
        var first = new InventoryBalance(store.Id, FirstProduct, created, stock, 2 * deadlines.Length);
        var second = new InventoryBalance(store.Id, SecondProduct, created, stock, 3 * deadlines.Length);
        db.AddRange(store, actor, first, second,
            new Product(FirstProduct, "FIRST", "First", null, 2m, created),
            new Product(SecondProduct, "SECOND", "Second", null, 3m, created));
        await db.SaveChangesAsync(ct);

        var orders = deadlines.Select((deadline, index) => new Order(new Guid(index + 1, 0, 0, new byte[8]), store.Id, actor.Id,
            created, deadline, [new OrderItem(FirstProduct, 2, 2m), new OrderItem(SecondProduct, 3, 3m)])).ToArray();
        foreach (var order in orders)
        {
            db.AddRange(order, new StockReservation(order, first), new StockReservation(order, second));
        }

        await db.SaveChangesAsync(ct);
        return orders.Select(order => new OrderExpiryCandidate(order.Id, order.StoreId, order.ExpiresAtUtc)).ToArray();
    }

    private static Task<int[]> ReadReservedAsync(RetailFlowDbContext db, CancellationToken ct) =>
        db.Inventory.OrderBy(row => row.ProductId).Select(row => row.Reserved).ToArrayAsync(ct);

    private static async Task WaitForExpiryAsync(RetailFlowDbContext db, Guid orderId, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        while (!await db.Orders.AnyAsync(row => row.Id == orderId && row.Status == OrderStatus.Expired, timeout.Token))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(25), timeout.Token);
        }
    }

    private sealed class ExpiryScanClock(DatabaseClock clock) : DbCommandInterceptor
    {
        private readonly TaskCompletionSource secondPage = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int pages;

        public Task SecondPage => secondPage.Task;

        public void AllowSecondPage() => resume.TrySetResult();

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("ORDER BY expires_at, id", StringComparison.Ordinal))
            {
                // Each scan observes one additional due order. Its cutoff has already been chosen.
                var page = Interlocked.Increment(ref pages);
                clock.UtcNow = Deadline.AddMinutes(page);
                if (page == 2)
                {
                    secondPage.TrySetResult();
                    await resume.Task.WaitAsync(cancellationToken);
                }
            }

            return result;
        }
    }
}
