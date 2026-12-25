using System.Data.Common;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using RetailFlow.Infrastructure.Persistence;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Theory]
    [InlineData(PostgresErrorCodes.DeadlockDetected, 1, 2, true)]
    [InlineData(PostgresErrorCodes.SerializationFailure, 1, 2, true)]
    [InlineData(PostgresErrorCodes.DeadlockDetected, 3, 3, false)]
    [InlineData(PostgresErrorCodes.QueryCanceled, 1, 1, false)]
    public Task OrderCreationRetriesOnlySelectedAbortedTransactions(string sqlState, int failures, int attempts, bool succeeds)
    {
        var diagnostics = new OrderReservationDiagnostics();
        return RunAsync(async (db, api, ct) =>
        {
            var (storeId, subject) = await SeedOrderCreationAsync(db, ct);
            var token = api.Token(subject);
            var baseline = await ReadOrderInventoryAsync(db, ct);
            await InjectOrderCommitFailureAsync(db, OrderReserved.EventType, sqlState, failures, ct);
            using var metrics = new MessagingMetricProbe();
            using var response = await SubmitOrderAsync(api, storeId, token, ct, key: "transaction-retry", reverse: true);
            Assert.Equal(attempts, await ReadCommitAttemptsAsync(db, ct));
            Assert.Equal(1, metrics.TotalSamples("retailflow.order.reservations"));
            Assert.Equal(1d, metrics.Sum("retailflow.order.reservations", ("outcome", succeeds ? "reserved" : "error")));
            Assert.Equal(attempts - 1, diagnostics.Retries);
            Assert.Equal(failures, diagnostics.Signals.Count(s => s.Kind != "retry"));
            Assert.Equal(sqlState == PostgresErrorCodes.DeadlockDetected ? failures : 0, diagnostics.Deadlocks);
            Assert.All(diagnostics.Signals, signal => Assert.Equal(("transaction-retry", sqlState), (signal.Key, signal.SqlState)));
            if (!succeeds)
            {
                await AssertOrderProblemAsync(response, HttpStatusCode.ServiceUnavailable, "service-unavailable", ct);
                await AssertNoOrderStateAsync(db, baseline, ct);
                using var recovered = await SubmitOrderAsync(api, storeId, token, ct, key: "transaction-retry");
                Assert.Equal(HttpStatusCode.Created, recovered.StatusCode);
            }
            else
            {
                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            }

            using var replay = await SubmitOrderAsync(api, storeId, token, ct, key: "transaction-retry");
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            await AssertSingleCommittedCartAsync(db, ct);
        }, configureServices: diagnostics.Configure);
    }

    [Fact]
    public Task OrderConfirmationRetriesADeadlockWithoutReapplyingStock() => RunAsync(async (db, api, ct) =>
    {
        var (orderId, _, token) = await SeedReservedOrderAsync(db, api, ct);
        await InjectOrderCommitFailureAsync(db, OrderConfirmed.EventType, PostgresErrorCodes.DeadlockDetected, 1, ct);
        using var confirmation = await api.SendAsync(HttpMethod.Post, ConfirmRoute(orderId), token, ct);
        Assert.Equal(HttpStatusCode.OK, confirmation.StatusCode);
        Assert.Equal(2, await ReadCommitAttemptsAsync(db, ct));

        using var replay = await api.SendAsync(HttpMethod.Post, ConfirmRoute(orderId), token, ct);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(2, await ReadCommitAttemptsAsync(db, ct));
        Assert.Equal(OrderStatus.Confirmed, await db.Orders.Select(row => row.Status).SingleAsync(ct));
        var balances = await ReadOrderInventoryAsync(db, ct);
        Assert.Equal(new[] { (8, 0), (7, 0) }, balances.Select(row => (row.OnHand, row.Reserved)));
        Assert.Equal(2, await db.InventoryMovements.CountAsync(row => row.Kind == InventoryMovementKind.Confirm, ct));
        Assert.Equal(1, await db.OutboxEvents.CountAsync(row => row.EventType == OrderConfirmed.EventType, ct));
    });

    [Fact]
    public Task OrderLockTimeoutRollsBackEarlierLinesWithoutRetry()
    {
        var diagnostics = new OrderReservationDiagnostics();
        var probe = new InventoryWriteProbe("UPDATE retailflow.inventory", expectedAttempts: 1);
        return RunAsync(async (db, api, ct) =>
        {
            var (storeId, subject) = await SeedOrderCreationAsync(db, ct);
            var token = api.Token(subject);
            var baseline = await ReadOrderInventoryAsync(db, ct);
            await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
            await connection.OpenAsync(ct);
            await using var barrier = await connection.BeginTransactionAsync(ct);
            await using var blocker = new NpgsqlCommand("""
                SELECT 1 FROM retailflow.inventory WHERE store_id = $1 AND product_id = $2 FOR NO KEY UPDATE
                """, connection, barrier);
            blocker.Parameters.AddWithValue(storeId);
            blocker.Parameters.AddWithValue(OrderLastProduct);
            Assert.Equal(1, await blocker.ExecuteScalarAsync(ct));

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var response = await SubmitOrderAsync(api, storeId, token, timeout.Token, key: "stock-lock-timeout", reverse: true);
            await AssertOrderProblemAsync(response, HttpStatusCode.ServiceUnavailable, "service-unavailable", ct);
            Assert.Equal(2, probe.Attempts);
            Assert.Equal(new[] { OrderFirstProduct, OrderLastProduct }, diagnostics.Updates("stock-lock-timeout"));
            Assert.Equal(1, diagnostics.Timeouts);
            Assert.Equal(0, diagnostics.Retries);
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, Assert.Single(diagnostics.Signals).SqlState);
            await AssertNoOrderStateAsync(db, baseline, ct);

            await barrier.RollbackAsync(ct);
            using var retry = await SubmitOrderAsync(api, storeId, token, ct, key: "stock-lock-timeout");
            Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
            await AssertSingleCommittedCartAsync(db, ct);
        }, probe, configureServices: diagnostics.Configure);
    }

    [Fact]
    public Task OrderCreationRecoversAnUncertainCommitOnlyThroughTheSameKey()
    {
        var probe = new LostCommitAcknowledgment();
        return RunAsync(async (db, api, ct) =>
        {
            var (storeId, subject) = await SeedOrderCreationAsync(db, ct);
            var token = api.Token(subject);
            using var first = await SubmitOrderAsync(api, storeId, token, ct, key: "uncertain-commit", reverse: true);
            await AssertOrderProblemAsync(first, HttpStatusCode.InternalServerError, "internal-error", ct);
            Assert.Equal(1, probe.Commits);
            var committed = await db.Orders.Select(row => row.Id).SingleAsync(ct);

            using var retry = await SubmitOrderAsync(api, storeId, token, ct, key: "uncertain-commit");
            Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
            Assert.Equal(committed, await ReadOrderIdAsync(retry, ct));
            await AssertSingleCommittedCartAsync(db, ct);
        }, probe);
    }

    private static async Task InjectOrderCommitFailureAsync(RetailFlowDbContext db, string eventType, string sqlState, int failures,
        CancellationToken ct)
    {
        await db.Database.ExecuteSqlRawAsync("""
            CREATE SEQUENCE retailflow.test_order_commit_attempts;
            CREATE TABLE retailflow.test_order_commit_fault (event_type text, sql_state text, failures integer);
            CREATE FUNCTION retailflow.inject_order_commit_fault() RETURNS trigger LANGUAGE plpgsql AS $fault$
            DECLARE
                fault retailflow.test_order_commit_fault%ROWTYPE;
            BEGIN
                SELECT * INTO fault FROM retailflow.test_order_commit_fault WHERE event_type = NEW.event_type;
                IF FOUND AND nextval('retailflow.test_order_commit_attempts') <= fault.failures THEN
                    RAISE EXCEPTION 'Injected order commit error' USING ERRCODE = fault.sql_state;
                END IF;
                RETURN NEW;
            END;
            $fault$;
            CREATE CONSTRAINT TRIGGER tr_test_order_commit_fault
                AFTER INSERT ON retailflow.outbox_events DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW EXECUTE FUNCTION retailflow.inject_order_commit_fault();
            """, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO retailflow.test_order_commit_fault VALUES ({eventType}, {sqlState}, {failures})
            """, ct);
    }

    private static Task<long> ReadCommitAttemptsAsync(RetailFlowDbContext db, CancellationToken ct) =>
        db.Database.SqlQueryRaw<long>("""SELECT last_value AS "Value" FROM retailflow.test_order_commit_attempts""").SingleAsync(ct);

    private static async Task AssertSingleCommittedCartAsync(RetailFlowDbContext db, CancellationToken ct)
    {
        Assert.Equal(1, await db.Orders.CountAsync(ct));
        Assert.Equal(1, await db.OutboxEvents.CountAsync(ct));
        Assert.Equal(1, await db.IdempotencyRecords.CountAsync(ct));
        Assert.Equal(2, await db.StockReservations.CountAsync(ct));
        Assert.Equal(2, await db.InventoryMovements.CountAsync(ct));
        Assert.Equal(new[] { 2, 3 }, (await ReadOrderInventoryAsync(db, ct)).Select(row => row.Reserved));
    }

    private sealed class LostCommitAcknowledgment : DbTransactionInterceptor
    {
        private int commits;
        public int Commits => Volatile.Read(ref commits);

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default) =>
            Interlocked.Increment(ref commits) == 1
                ? Task.FromException(new NpgsqlException("Injected loss of commit acknowledgment.", new TimeoutException()))
                : Task.CompletedTask;
    }
}
