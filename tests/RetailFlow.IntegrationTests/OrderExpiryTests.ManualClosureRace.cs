using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using RetailFlow.Infrastructure.Persistence;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class OrderExpiryTests
{
    [Theory]
    [InlineData(OrderStatus.Confirmed)]
    [InlineData(OrderStatus.Cancelled)]
    public Task ManualClosureAndExpiryRace_WorkerSkipsAnUncommittedClosure(OrderStatus manualStatus) => database.RunAsync(async (options, ct) =>
    {
        await using var db = new RetailFlowDbContext(options);
        var orders = await SeedAsync(db, ct, Deadline, Deadline.AddMinutes(1));
        var target = orders[0];
        var actor = await db.UserAccounts.Select(row => row.Id).SingleAsync(ct);
        var correlation = Guid.NewGuid();
        var decisionTime = Deadline.AddMicroseconds(-1);
        var clock = new DatabaseClock { UtcNow = decisionTime };
        var gate = new CommitGate();
        var workerClaim = new WorkerClaimProbe();
        using var host = CreateExpiryHost(db, clock, workerClaim);
        var timedOptions = new DbContextOptionsBuilder<RetailFlowDbContext>(options).AddInterceptors(clock, gate).Options;
        await using var commandDb = new RetailFlowDbContext(timedOptions);
        var closure = new PostgresOrderClosure(commandDb, timedOptions);
        var attempt = CloseManuallyAsync(closure, manualStatus, actor, target, correlation, ct);
        try
        {
            await gate.Waiting.WaitAsync(TimeSpan.FromSeconds(10), ct);
            clock.UtcNow = Deadline;
            await host.StartAsync(ct);
            Assert.False(await workerClaim.ReturnedOrder.WaitAsync(TimeSpan.FromSeconds(10), ct));
            Assert.False(attempt.IsCompleted);
            Assert.Equal(OrderStatus.Reserved, await db.Orders.Where(row => row.Id == target.OrderId)
                .Select(row => row.Status).SingleAsync(ct));
            Assert.Equal(new[] { 4, 6 }, await ReadReservedAsync(db, ct));
            Assert.False(await db.OutboxEvents.AnyAsync(ct));
        }
        finally
        {
            gate.Open();
            await Task.WhenAll(attempt, host.StopAsync());
        }

        Assert.Equal(OrderClosureOutcome.Closed, await attempt);
        Assert.Equal(OrderClosureOutcome.Closed, await CloseManuallyAsync(closure, manualStatus, actor, target, Guid.NewGuid(), ct));
        Assert.Empty(await closure.FindDueOrdersAsync(null, 10, ct));
        Assert.Equal(OrderClosureOutcome.InvalidState, await closure.ExpireAsync(target, ct));
        await AssertSingleTerminalEffectAsync(db, orders, manualStatus, decisionTime, actor, correlation, ct);
    });

    [Theory]
    [InlineData(OrderStatus.Confirmed)]
    [InlineData(OrderStatus.Cancelled)]
    public Task ManualClosureAndExpiryRace_WaitingCommandSeesCommittedExpiry(OrderStatus manualStatus) => database.RunAsync(async (options, ct) =>
    {
        await using var db = new RetailFlowDbContext(options);
        var orders = await SeedAsync(db, ct, Deadline, Deadline.AddMinutes(1));
        var target = orders[0];
        var actor = await db.UserAccounts.Select(row => row.Id).SingleAsync(ct);
        var clock = new DatabaseClock { UtcNow = Deadline };
        using var host = CreateExpiryHost(db, clock);
        var timedOptions = new DbContextOptionsBuilder<RetailFlowDbContext>(options).AddInterceptors(clock).Options;
        await using var commandDb = new RetailFlowDbContext(timedOptions);
        var closure = new PostgresOrderClosure(commandDb, timedOptions);

        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct);
        await using var blocker = await connection.BeginTransactionAsync(ct);
        await LockFirstBalanceAsync(connection, blocker, target.StoreId, ct);

        Task<OrderClosureOutcome>? attempt = null;
        try
        {
            try
            {
                await host.StartAsync(ct);
                await PostgreSqlTestDatabase.WaitForBlockedStatementsAsync(db, "SELECT * FROM retailflow.inventory", ct);
                attempt = CloseManuallyAsync(closure, manualStatus, actor, target, Guid.NewGuid(), ct);
                await PostgreSqlTestDatabase.WaitForBlockedStatementsAsync(db, "SELECT * FROM retailflow.orders WHERE id", ct);
                Assert.False(attempt.IsCompleted);
            }
            finally
            {
                await blocker.RollbackAsync(ct);
                if (attempt is not null)
                {
                    await attempt;
                }
            }

            Assert.Equal(OrderClosureOutcome.InvalidState, await attempt);
        }
        finally
        {
            await host.StopAsync();
        }

        Assert.Equal(OrderClosureOutcome.Closed, await closure.ExpireAsync(target, ct));
        Assert.Equal(OrderClosureOutcome.InvalidState, await CloseManuallyAsync(closure, manualStatus, actor, target, Guid.NewGuid(), ct));
        await AssertSingleTerminalEffectAsync(db, orders, OrderStatus.Expired, Deadline, null, null, ct);
    });

    [Fact]
    public Task ManualClosureAndExpiryRace_ConfirmationRechecksTheClockAfterAnInventoryLockWait() => database.RunAsync(async (options, ct) =>
    {
        await using var db = new RetailFlowDbContext(options);
        var orders = await SeedAsync(db, ct, Deadline, Deadline.AddMinutes(1));
        var target = orders[0];
        var actor = await db.UserAccounts.Select(row => row.Id).SingleAsync(ct);
        var clock = new DatabaseClock { UtcNow = Deadline.AddMicroseconds(-1) };
        var workerClaim = new WorkerClaimProbe();
        using var host = CreateExpiryHost(db, clock, workerClaim);
        var timedOptions = new DbContextOptionsBuilder<RetailFlowDbContext>(options).AddInterceptors(clock).Options;
        await using var commandDb = new RetailFlowDbContext(timedOptions);
        var closure = new PostgresOrderClosure(commandDb, timedOptions);

        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct);
        await using var blocker = await connection.BeginTransactionAsync(ct);
        await LockFirstBalanceAsync(connection, blocker, target.StoreId, ct);

        var confirmation = closure.ConfirmAsync(actor, target.StoreId, target.OrderId, Guid.NewGuid(), ct);
        try
        {
            try
            {
                await PostgreSqlTestDatabase.WaitForBlockedStatementsAsync(db, "SELECT * FROM retailflow.inventory", ct);
                clock.UtcNow = Deadline;
                await host.StartAsync(ct);
                Assert.False(await workerClaim.ReturnedOrder.WaitAsync(TimeSpan.FromSeconds(10), ct));
                Assert.False(confirmation.IsCompleted);
            }
            finally
            {
                await blocker.RollbackAsync(ct);
                await confirmation;
            }

            Assert.Equal(OrderClosureOutcome.DeadlineReached, await confirmation);
            await WaitForExpiryAsync(db, target.OrderId, ct);
        }
        finally
        {
            await host.StopAsync();
        }

        await AssertSingleTerminalEffectAsync(db, orders, OrderStatus.Expired, Deadline, null, null, ct);
    });

    private static Task<OrderClosureOutcome> CloseManuallyAsync(PostgresOrderClosure closure, OrderStatus status, Guid actor,
        OrderExpiryCandidate target, Guid correlation, CancellationToken ct) =>
        status == OrderStatus.Confirmed
            ? closure.ConfirmAsync(actor, target.StoreId, target.OrderId, correlation, ct)
            : closure.CancelAsync(actor, target.StoreId, target.OrderId, correlation, ct);

    private static async Task LockFirstBalanceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid storeId,
        CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT 1 FROM retailflow.inventory WHERE store_id = $1 AND product_id = $2 FOR NO KEY UPDATE
            """, connection, transaction);
        command.Parameters.AddWithValue(storeId);
        command.Parameters.AddWithValue(FirstProduct);
        Assert.Equal(1, await command.ExecuteScalarAsync(ct));
    }

    private static async Task AssertSingleTerminalEffectAsync(RetailFlowDbContext db, OrderExpiryCandidate[] orders,
        OrderStatus status, DateTime closedAt, Guid? actor, Guid? correlation, CancellationToken ct)
    {
        var target = orders[0];
        var saved = await db.Orders.AsNoTracking().SingleAsync(row => row.Id == target.OrderId, ct);
        Assert.Equal((status, closedAt, actor), (saved.Status, saved.ClosedAtUtc, saved.ClosedByUserId));
        Assert.Equal(OrderStatus.Reserved, await db.Orders.Where(row => row.Id == orders[1].OrderId).Select(row => row.Status).SingleAsync(ct));

        var confirmed = status == OrderStatus.Confirmed;
        var firstOnHand = confirmed ? 8 : 10;
        var secondOnHand = confirmed ? 7 : 10;
        var balances = await db.Inventory.OrderBy(row => row.ProductId)
            .Select(row => new { row.OnHand, row.Reserved }).ToArrayAsync(ct);
        Assert.Equal(new[] { (firstOnHand, 2), (secondOnHand, 3) }, balances.Select(row => (row.OnHand, row.Reserved)));
        var reservations = await db.StockReservations.AsNoTracking().ToArrayAsync(ct);
        Assert.Equal(4, reservations.Length);
        var reservationState = confirmed ? StockReservationState.Consumed : StockReservationState.Released;
        Assert.All(reservations.Where(row => row.OrderId == target.OrderId),
            row => Assert.Equal((reservationState, closedAt), (row.State, row.ClosedAtUtc)));
        Assert.All(reservations.Where(row => row.OrderId == orders[1].OrderId),
            row => Assert.Equal((StockReservationState.Active, (DateTime?)null), (row.State, row.ClosedAtUtc)));

        var message = await db.OutboxEvents.AsNoTracking().SingleAsync(ct);
        var eventType = status switch
        {
            OrderStatus.Confirmed => OrderConfirmed.EventType,
            OrderStatus.Cancelled => OrderCancelled.EventType,
            OrderStatus.Expired => OrderExpired.EventType,
            _ => throw new ArgumentOutOfRangeException(nameof(status))
        };
        Assert.Equal((eventType, target.OrderId, target.StoreId, closedAt),
            (message.EventType, message.OrderId, message.StoreId, message.CreatedAtUtc));
        using var body = JsonDocument.Parse(message.Payload);
        var eventCorrelation = body.RootElement.GetProperty("correlationId").GetGuid();
        Assert.NotEqual(Guid.Empty, eventCorrelation);
        if (correlation is { } expectedCorrelation)
        {
            Assert.Equal(expectedCorrelation, eventCorrelation);
        }

        var movements = await db.InventoryMovements.OrderBy(row => row.ProductId).ToArrayAsync(ct);
        Assert.Equal(new[] { (FirstProduct, 10, firstOnHand, 4, 2), (SecondProduct, 10, secondOnHand, 6, 3) },
            movements.Select(row => (row.ProductId, row.OnHandBefore, row.OnHandAfter, row.ReservedBefore, row.ReservedAfter)));
        var kind = confirmed ? InventoryMovementKind.Confirm : InventoryMovementKind.Release;
        var workerName = status == OrderStatus.Expired ? "order-expiry" : null;
        Assert.All(movements, row => Assert.Equal(
            (kind, target.OrderId, actor, workerName, message.EventId, eventCorrelation, closedAt),
            (row.Kind, row.OrderId, row.ActorUserId, row.WorkerName, row.EventId, row.CorrelationId, row.OccurredAtUtc)));
    }

    private sealed class CommitGate : DbTransactionInterceptor
    {
        private readonly TaskCompletionSource waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Waiting => waiting.Task;

        public void Open() => released.TrySetResult();

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            waiting.TrySetResult();
            await released.Task.WaitAsync(cancellationToken);
            return result;
        }
    }

    private sealed class WorkerClaimProbe : DbCommandInterceptor
    {
        private readonly TaskCompletionSource<bool> returnedOrder = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<bool> ReturnedOrder => returnedOrder.Task;

        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("SELECT * FROM retailflow.orders WHERE id", StringComparison.Ordinal))
            {
                returnedOrder.TrySetResult(result.HasRows);
            }

            return ValueTask.FromResult(result);
        }
    }
}
