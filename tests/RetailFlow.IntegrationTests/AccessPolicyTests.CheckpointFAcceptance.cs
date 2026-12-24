using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RetailFlow.Api.Http;
using RetailFlow.Api.Orders;
using RetailFlow.Application.Access;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Infrastructure.Persistence;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Fact]
    public Task CheckpointFReservesExactly100Of500ConcurrentHttpOrders() =>
        AssertConcurrentReservationsAsync(stock: 100, requestCount: 500, repetitions: 3);

    [Fact]
    public Task TwentyIndependentOrdersReserveExactlyTenAvailableUnits() =>
        AssertConcurrentReservationsAsync(stock: 10, requestCount: 20);

    private const int ReservationPoolSize = 32;

    private async Task AssertConcurrentReservationsAsync(int stock, int requestCount, int repetitions = 1)
    {
        var runId = Guid.NewGuid();
        var trials = new List<ReservationTrial>();
        var failures = new List<Exception>();
        for (var number = 1; number <= repetitions; number++)
        {
            var trial = new ReservationTrial(number);
            trials.Add(trial);
            // A second gate at the SQL boundary requires overlapping transactions even on a slow host.
            var writers = new InventoryWriteProbe("UPDATE retailflow.inventory", expectedAttempts: 2);
            var failure = await Record.ExceptionAsync(() => RunAsync(
                (db, api, ct) => RunReservationTrialAsync(db, api, ct, stock, requestCount, runId, trial, writers),
                writers, maxPoolSize: ReservationPoolSize, testTimeout: TimeSpan.FromMinutes(3),
                configureServices: services => services.Configure<ApiRateLimits>(limits => limits.OrderCreation = requestCount)));
            if (failure is not null)
            {
                trial.FailureType = failure.GetType().Name;
                failures.Add(failure);
            }
        }

        var report = new
        {
            schemaVersion = 1,
            runId,
            generatedAtUtc = DateTimeOffset.UtcNow,
            endpoint = $"POST {CreateOrderRequest.Route}",
            stock,
            requestCount,
            unitsPerOrder = 1,
            repetitions,
            maxPoolSize = ReservationPoolSize,
            passed = failures.Count == 0,
            trials
        };
        var path = await WriteConcurrencyReportAsync(requestCount.ToString(), runId, report);
        if (failures.Count > 0)
        {
            throw new AggregateException($"Reservation trial failures. Report: {path}", failures);
        }
    }

    private async Task<string> WriteConcurrencyReportAsync(string scenario, Guid runId, object report)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "RetailFlow.slnx")))
        {
            directory = directory.Parent;
        }
        var results = Directory.CreateDirectory(Path.Combine(directory?.FullName ?? AppContext.BaseDirectory,
            "TestResults", "order-concurrency"));
        var path = Path.Combine(results.FullName, $"orders-{scenario}-{runId:N}.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(report, JsonSerializerOptions.Web));
        output.WriteLine("Concurrency report: {0}", path);
        return path;
    }

    private async Task RunReservationTrialAsync(RetailFlowDbContext db, PolicyApi api, CancellationToken ct,
        int stock, int requestCount, Guid runId, ReservationTrial trial, InventoryWriteProbe writers)
    {
        var store = MakeStore("CHECKPOINT-F");
        var actor = User("checkpoint-f-associate");
        var product = new Product(SeedId.Product("ACCEPTANCE-01"), "ACCEPTANCE-01", "Acceptance fixture", null, 1.25m, CreatedAt);
        db.AddRange(store, actor, product, Membership(actor, store, StoreRoles.Associate),
            new InventoryBalance(store.Id, product.Id, CreatedAt, onHand: stock));
        await db.SaveChangesAsync(ct);
        var before = await ReadAcceptanceCountsAsync(db, ct);
        trial.Before = before;
        Assert.Equal(new AcceptanceCounts(stock, 0, stock, 0, 0, 0, 0, 0, 0, 0, 0, 0), before);

        var token = api.Token(actor.IdentitySubject);
        var cart = new { storeId = store.Id, items = new[] { new { productId = product.Id, quantity = 1 } } };
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // SubmitAsync reaches its first await synchronously, so all requests are waiting before release.
        var contenders = Enumerable.Range(1, requestCount)
            .Select(index => SubmitAsync($"order-{runId:N}-{trial.Number:D2}-{index:D3}")).ToArray();
        var elapsed = Stopwatch.StartNew();
        start.SetResult();
        var outcomes = await Task.WhenAll(contenders);
        elapsed.Stop();
        trial.ElapsedMilliseconds = elapsed.ElapsedMilliseconds;
        trial.Outcomes = outcomes;
        trial.UpdateAttempts = writers.Attempts;
        output.WriteLine("Trial {0}", trial.Number);

        var accepted = outcomes.Where(result => result.IsAccepted).ToArray();
        var stockRejections = outcomes.Count(result => result.IsStockRejection);
        var unexpected = outcomes.Where(result => !result.IsAccepted && !result.IsStockRejection).ToArray();
        output.WriteLine("http requested={0} completed={1} responses={2} accepted={3} insufficient_stock={4} unexpected={5} elapsed_ms={6}",
            requestCount, outcomes.Length, outcomes.Count(result => result.Status.HasValue), accepted.Length, stockRejections,
            unexpected.Length, elapsed.ElapsedMilliseconds);
        foreach (var group in outcomes.GroupBy(result => (result.Status, result.Code, result.Failure)))
        {
            output.WriteLine("classification status={0} code={1} failure={2} count={3}",
                group.Key.Status, group.Key.Code, group.Key.Failure, group.Count());
        }

        var counts = await ReadAcceptanceCountsAsync(db, ct);
        trial.After = counts;
        var committed = await ReadValidAcceptanceOrdersAsync(db, stock, ct);
        trial.MatchedOrders = committed.Count;
        var created = outcomes.Count(row => row.Status == 201);
        var peak = Math.Max(counts.PeakReserved, Math.Max(counts.PendingUnits, counts.Reserved));
        var oversold = Math.Max(0, Math.Max(created, peak) - stock);
        trial.OversoldUnits = oversold;
        output.WriteLine("postgres {0} valid_matching_rows={1} oversold={2}", JsonSerializer.Serialize(counts), committed.Count, oversold);

        await AssertStockInvariantsAsync(db, ct);
        Assert.Empty(unexpected);
        Assert.Equal(requestCount, trial.DistinctKeys);
        Assert.Equal(requestCount, outcomes.Select(row => row.CorrelationId).Distinct().Count());
        Assert.Equal(stock, accepted.Select(row => row.OrderId).Distinct().Count());
        Assert.True(writers.Attempts >= requestCount, $"Only {writers.Attempts} inventory update attempts.");
        Assert.Equal(requestCount, outcomes.Length);
        Assert.Equal(stock, accepted.Length);
        Assert.Equal(requestCount - stock, stockRejections);
        Assert.Equal(0, oversold);
        Assert.Equal(new AcceptanceCounts(stock, stock, 0, 0, stock, stock, stock, stock, stock, stock, stock, 0, stock, stock), counts);
        Assert.Equal(Enumerable.Range(1, stock), committed.Select(row => row.ReservedAfter).Order());
        Assert.Equal(accepted.Select(result => (result.Key, result.OrderId, result.CorrelationId)).OrderBy(row => row.Key, StringComparer.Ordinal),
            committed.Select(row => (row.Key, (Guid?)row.OrderId, (Guid?)row.CorrelationId)).OrderBy(row => row.Key, StringComparer.Ordinal));

        async Task<AcceptanceResponse> SubmitAsync(string key)
        {
            await start.Task;
            int? status = null;
            try
            {
                using var response = await api.SendAsync(HttpMethod.Post, CreateOrderRequest.Route, token, ct, cart, key);
                status = (int)response.StatusCode;
                var correlation = Guid.Parse(response.Headers.GetValues("X-Correlation-ID").Single());
                var media = response.Content.Headers.ContentType?.MediaType;
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                var body = json.RootElement;
                if (response.StatusCode == HttpStatusCode.Created && media == "application/json")
                {
                    var id = body.GetProperty("id").GetGuid();
                    var line = body.GetProperty("items").EnumerateArray().Single();
                    var valid = id != Guid.Empty && correlation != Guid.Empty && body.GetProperty("storeId").GetGuid() == store.Id &&
                        body.GetProperty("status").GetString() == "reserved" && body.GetProperty("totalAmount").GetDecimal() == 1.25m &&
                        line.GetProperty("productId").GetGuid() == product.Id && line.GetProperty("quantity").GetInt32() == 1 &&
                        response.Headers.Location?.OriginalString == $"/api/v1/stores/{store.Id:D}/orders/{id:D}" &&
                        response.Headers.GetValues(CreateOrderRequest.ReplayHeader).Single() == "false";
                    return new AcceptanceResponse(key, status, null, id, correlation, valid ? null : "invalid-created-response");
                }

                var code = body.TryGetProperty("code", out var problem) ? problem.GetString() : null;
                var isStockProblem = response.StatusCode == HttpStatusCode.Conflict && media == "application/problem+json" &&
                    correlation != Guid.Empty && body.GetProperty("correlationId").GetGuid() == correlation &&
                    code == "insufficient-stock" && body.GetProperty("status").GetInt32() == 409 &&
                    body.GetProperty("type").GetString() == "/api/v1/problems/insufficient-stock";
                return new AcceptanceResponse(key, status, code, null, correlation, isStockProblem ? null : "unexpected-http-response");
            }
            catch (Exception error)
            {
                return new AcceptanceResponse(key, status, null, null, null, error.GetType().Name);
            }
        }
    }

    private static Task<AcceptanceCounts> ReadAcceptanceCountsAsync(RetailFlowDbContext db, CancellationToken ct) =>
        db.Database.SqlQueryRaw<AcceptanceCounts>("""
            SELECT on_hand AS "OnHand", reserved AS "Reserved", on_hand - reserved AS "Available",
                (SELECT coalesce(sum(l.quantity), 0) FROM retailflow.order_items l
                    JOIN retailflow.orders o ON o.id = l.order_id AND o.store_id = l.store_id
                    WHERE o.status = 'pending') AS "PendingUnits",
                (SELECT coalesce(max(reserved_after), 0) FROM retailflow.inventory_movements) AS "PeakReserved",
                (SELECT count(*) FROM retailflow.inventory WHERE on_hand < 0 OR reserved < 0 OR on_hand < reserved) AS "InvalidBalances",
                (SELECT count(*) FROM retailflow.orders) AS "Orders",
                (SELECT count(*) FROM retailflow.order_items) AS "Items",
                (SELECT count(*) FROM retailflow.stock_reservations) AS "Reservations",
                (SELECT count(*) FROM retailflow.order_events) AS "History",
                (SELECT count(*) FROM retailflow.outbox_events) AS "Outbox",
                (SELECT count(*) FROM retailflow.inventory_movements) AS "Movements",
                (SELECT count(*) FROM retailflow.idempotency_records) AS "Keys",
                (SELECT count(*) FROM (
                    SELECT actor_user_id, operation, idempotency_key FROM retailflow.idempotency_records
                    GROUP BY actor_user_id, operation, idempotency_key HAVING count(*) > 1
                ) duplicates) AS "DuplicateKeys"
            FROM retailflow.inventory
            """).SingleAsync(ct);

    private static Task<List<CommittedAcceptanceOrder>> ReadValidAcceptanceOrdersAsync(RetailFlowDbContext db, int stock, CancellationToken ct) =>
        db.Database.SqlQuery<CommittedAcceptanceOrder>($"""
            SELECT k.idempotency_key AS "Key", o.id AS "OrderId", h.correlation_id AS "CorrelationId",
                m.reserved_after AS "ReservedAfter"
            FROM retailflow.orders o
            JOIN retailflow.order_items l ON (l.order_id, l.store_id) = (o.id, o.store_id)
            JOIN retailflow.stock_reservations r ON (r.order_id, r.store_id, r.product_id) = (o.id, o.store_id, l.product_id)
            JOIN retailflow.inventory b ON (b.store_id, b.product_id) = (r.store_id, r.product_id)
            JOIN retailflow.order_events h ON h.order_id = o.id
            JOIN retailflow.outbox_events e ON (e.order_id, e.store_id) = (o.id, o.store_id)
            JOIN retailflow.inventory_movements m ON (m.order_id, m.store_id, m.product_id, m.event_id) = (o.id, o.store_id, l.product_id, e.event_id)
            JOIN retailflow.idempotency_records k ON (k.order_id, k.store_id, k.actor_user_id) = (o.id, o.store_id, o.created_by_user_id)
            WHERE o.status = 'pending' AND o.closed_at IS NULL AND o.closed_by_user_id IS NULL AND o.expires_at > o.created_at
                AND o.currency = 'USD' AND o.total_amount = 1.25 AND l.quantity = 1 AND l.unit_price = 1.25
                AND h.sequence = 1 AND h.event_type = 'order.reserved' AND h.occurred_at = o.created_at
                AND h.actor_user_id = o.created_by_user_id AND h.process_name IS NULL
                AND e.aggregate_id = o.id AND e.event_type = 'order.reserved' AND e.schema_version = 1
                AND e.occurred_at = o.created_at AND e.published_at IS NULL AND e.attempt_count = 0
                AND e.payload ->> 'orderId' = o.id::text AND e.payload ->> 'storeId' = o.store_id::text
                AND e.payload ->> 'actorUserId' = o.created_by_user_id::text
                AND e.payload ->> 'correlationId' = h.correlation_id::text
                AND (e.payload ->> 'expiresAt')::timestamptz = o.expires_at
                AND m.kind = 'reserve' AND m.actor_user_id = o.created_by_user_id AND m.correlation_id = h.correlation_id
                AND m.occurred_at = o.created_at AND m.on_hand_before = {stock} AND m.on_hand_after = {stock}
                AND m.reserved_before >= 0 AND m.reserved_after = m.reserved_before + 1
                AND k.operation = 'orders.create' AND k.status = 'completed' AND k.response_status = 201
                AND k.completed_at IS NOT NULL AND NOT k.is_legacy_store_binding AND octet_length(k.request_hash) = 32
            """).ToListAsync(ct);

    private sealed class ReservationTrial(int number)
    {
        public int Number { get; } = number;
        public DateTimeOffset StartedAtUtc { get; } = DateTimeOffset.UtcNow;
        public string? FailureType { get; set; }
        public bool Passed => FailureType is null;
        public AcceptanceCounts? Before { get; set; }
        public AcceptanceCounts? After { get; set; }
        public long? ElapsedMilliseconds { get; set; }
        public int? UpdateAttempts { get; set; }
        public int? MatchedOrders { get; set; }
        public long? OversoldUnits { get; set; }
        public int Completed => Outcomes.Length;
        public int DistinctKeys => Outcomes.Select(row => row.Key).Distinct(StringComparer.Ordinal).Count();
        public int Accepted => Outcomes.Count(row => row.IsAccepted);
        public int InsufficientStock => Outcomes.Count(row => row.IsStockRejection);
        public int Unexpected => Completed - Accepted - InsufficientStock;
        public AcceptanceResponse[] Outcomes { get; set; } = [];
    }

    private sealed record AcceptanceResponse(string Key, int? Status, string? Code, Guid? OrderId, Guid? CorrelationId, string? Failure)
    {
        public bool IsAccepted => Status == 201 && Failure is null;
        public bool IsStockRejection => Status == 409 && Code == "insufficient-stock" && Failure is null;
    }

    private sealed record AcceptanceCounts(int OnHand, int Reserved, int Available, long InvalidBalances, long Orders, long Items,
        long Reservations, long History, long Outbox, long Movements, long Keys, long DuplicateKeys, long PendingUnits = 0, int PeakReserved = 0);

    private sealed record CommittedAcceptanceOrder(string Key, Guid OrderId, Guid CorrelationId, int ReservedAfter);
}
