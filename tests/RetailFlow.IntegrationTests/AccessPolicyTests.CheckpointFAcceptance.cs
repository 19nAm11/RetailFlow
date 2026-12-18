using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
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
    public Task CheckpointFReservesExactly100Of500ConcurrentHttpOrders() => RunAsync(async (db, api, ct) =>
    {
        const int stock = 100;
        const int requestCount = 500;
        var store = MakeStore("CHECKPOINT-F");
        var actor = User("checkpoint-f-associate");
        var product = new Product(Guid.NewGuid(), "ACCEPTANCE-01", "Acceptance fixture", null, 1.25m, CreatedAt);
        db.AddRange(store, actor, product, Membership(actor, store, StoreRoles.Associate),
            new InventoryBalance(store.Id, product.Id, CreatedAt, onHand: stock));
        await db.SaveChangesAsync(ct);
        var before = await ReadAcceptanceCountsAsync(db, ct);
        Assert.Equal(new AcceptanceCounts(stock, 0, stock, 0, 0, 0, 0, 0, 0, 0, 0, 0), before);

        var token = api.Token(actor.IdentitySubject);
        var cart = new { storeId = store.Id, items = new[] { new { productId = product.Id, quantity = 1 } } };
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var contenders = Enumerable.Range(1, requestCount).Select(index => SubmitAsync($"checkpoint-f-{index:D3}")).ToArray();
        var elapsed = Stopwatch.StartNew();
        start.SetResult();
        var outcomes = await Task.WhenAll(contenders);
        elapsed.Stop();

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
        var committed = await ReadValidAcceptanceOrdersAsync(db, ct);
        var oversold = Math.Max(0, Math.Max(accepted.Length, counts.Reserved) - stock);
        output.WriteLine("postgres {0} valid_matching_rows={1} oversold={2}", JsonSerializer.Serialize(counts), committed.Count, oversold);

        Assert.Empty(unexpected);
        Assert.Equal(requestCount, outcomes.Length);
        Assert.Equal(stock, accepted.Length);
        Assert.Equal(requestCount - stock, stockRejections);
        Assert.Equal(0, oversold);
        Assert.Equal(new AcceptanceCounts(stock, stock, 0, 0, stock, stock, stock, stock, stock, stock, stock, 0), counts);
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
                var media = response.Content.Headers.ContentType?.MediaType;
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                var body = json.RootElement;
                if (response.StatusCode == HttpStatusCode.Created && media == "application/json")
                {
                    var id = body.GetProperty("id").GetGuid();
                    var line = body.GetProperty("items").EnumerateArray().Single();
                    var correlation = Guid.Parse(response.Headers.GetValues("X-Correlation-ID").Single());
                    var valid = id != Guid.Empty && correlation != Guid.Empty && body.GetProperty("storeId").GetGuid() == store.Id &&
                        body.GetProperty("status").GetString() == "reserved" && body.GetProperty("totalAmount").GetDecimal() == 1.25m &&
                        line.GetProperty("productId").GetGuid() == product.Id && line.GetProperty("quantity").GetInt32() == 1 &&
                        response.Headers.Location?.OriginalString == $"/api/v1/stores/{store.Id:D}/orders/{id:D}" &&
                        response.Headers.GetValues(CreateOrderRequest.ReplayHeader).Single() == "false";
                    return new AcceptanceResponse(key, status, null, id, correlation, valid ? null : "invalid-created-response");
                }

                var code = body.TryGetProperty("code", out var problem) ? problem.GetString() : null;
                var isStockProblem = response.StatusCode == HttpStatusCode.Conflict && media == "application/problem+json" &&
                    code == "insufficient-stock" && body.GetProperty("status").GetInt32() == 409 &&
                    body.GetProperty("type").GetString() == "/api/v1/problems/insufficient-stock";
                return new AcceptanceResponse(key, status, code, null, null, isStockProblem ? null : "unexpected-http-response");
            }
            catch (Exception error)
            {
                return new AcceptanceResponse(key, status, null, null, null, error.GetType().Name);
            }
        }
    }, maxPoolSize: 32, testTimeout: TimeSpan.FromMinutes(3));

    private static Task<AcceptanceCounts> ReadAcceptanceCountsAsync(RetailFlowDbContext db, CancellationToken ct) =>
        db.Database.SqlQueryRaw<AcceptanceCounts>("""
            SELECT on_hand AS "OnHand", reserved AS "Reserved", on_hand - reserved AS "Available",
                (SELECT count(*) FROM retailflow.inventory WHERE reserved < 0 OR on_hand < reserved) AS "InvalidBalances",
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

    private static Task<List<CommittedAcceptanceOrder>> ReadValidAcceptanceOrdersAsync(RetailFlowDbContext db, CancellationToken ct) =>
        db.Database.SqlQueryRaw<CommittedAcceptanceOrder>("""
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
                AND m.occurred_at = o.created_at AND m.on_hand_before = 100 AND m.on_hand_after = 100
                AND m.reserved_before >= 0 AND m.reserved_after = m.reserved_before + 1
                AND k.operation = 'orders.create' AND k.status = 'completed' AND k.response_status = 201
                AND k.completed_at IS NOT NULL AND NOT k.is_legacy_store_binding AND octet_length(k.request_hash) = 32
            """).ToListAsync(ct);

    private sealed record AcceptanceResponse(string Key, int? Status, string? Code, Guid? OrderId, Guid? CorrelationId, string? Failure)
    {
        public bool IsAccepted => Status == 201 && Failure is null;
        public bool IsStockRejection => Status == 409 && Code == "insufficient-stock" && Failure is null;
    }

    private sealed record AcceptanceCounts(int OnHand, int Reserved, int Available, long InvalidBalances, long Orders, long Items,
        long Reservations, long History, long Outbox, long Movements, long Keys, long DuplicateKeys);

    private sealed record CommittedAcceptanceOrder(string Key, Guid OrderId, Guid CorrelationId, int ReservedAfter);
}
