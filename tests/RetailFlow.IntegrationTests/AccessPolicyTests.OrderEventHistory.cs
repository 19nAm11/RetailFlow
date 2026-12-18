using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Api.Orders;
using RetailFlow.Application.Access;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Infrastructure.Persistence.Entities;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Theory]
    [InlineData(OrderStatus.Confirmed, OrderConfirmed.EventType)]
    [InlineData(OrderStatus.Cancelled, OrderCancelled.EventType)]
    [InlineData(OrderStatus.Expired, OrderExpired.EventType)]
    public Task OrderEventHistoryMatchesCommittedTransitions(OrderStatus terminalStatus, string terminalType)
    {
        var clock = new DatabaseClock { UtcNow = new DateTime(2040, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        return RunAsync(async (db, api, ct) =>
        {
            const string key = "order-history";
            var (storeId, subject) = await SeedOrderCreationAsync(db, ct);
            var token = api.Token(subject);
            using var created = await SubmitOrderAsync(api, storeId, token, ct, key);
            var opening = await ReadOrderJsonAsync(created, HttpStatusCode.Created, ct);
            var orderId = opening.GetProperty("id").GetGuid();
            Assert.Equal("reserved", opening.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, opening.GetProperty("closedAt").ValueKind);
            var order = await db.Orders.AsNoTracking().SingleAsync(row => row.Id == orderId, ct);
            var user = new OrderEventActor("user", order.CreatedByUserId, null);
            var reserved = new OrderEventDetails(1, OrderReserved.EventType, order.CreatedAtUtc, user, ReadCorrelation(created));
            var openingHistory = await ReadOrderEventsAsync(api, orderId, token, ct);
            Assert.Equal(orderId, openingHistory.OrderId);
            Assert.Equal(reserved, Assert.Single(openingHistory.Events));

            OrderEventActor terminalActor;
            DateTime closedAt;
            Guid terminalCorrelation;
            JsonElement? closeBody = null;
            if (terminalStatus == OrderStatus.Expired)
            {
                closedAt = order.ExpiresAtUtc;
                clock.UtcNow = closedAt;
                var options = new DbContextOptionsBuilder<RetailFlowDbContext>();
                options.UseRetailFlowPostgres(db.Database.GetConnectionString()!);
                options.AddInterceptors(clock);
                await using var workerDb = new RetailFlowDbContext(options.Options);
                var closure = new PostgresOrderClosure(workerDb, options.Options);
                var candidate = Assert.Single(await closure.FindDueOrdersAsync(null, 10, ct));
                Assert.Equal(orderId, candidate.OrderId);
                Assert.Equal(OrderClosureOutcome.Closed, await closure.ExpireAsync(candidate, ct));
                Assert.Equal(OrderClosureOutcome.Closed, await closure.ExpireAsync(candidate, ct));
                terminalActor = new OrderEventActor("worker", null, "order-expiry");
                terminalCorrelation = await db.InventoryMovements.Where(row => row.OrderId == orderId && row.Kind == InventoryMovementKind.Release)
                    .Select(row => row.CorrelationId).Distinct().SingleAsync(ct);
            }
            else
            {
                // Equal timestamps make sequence order observable without depending on wall-clock timing.
                closedAt = order.CreatedAtUtc;
                clock.UtcNow = closedAt;
                var route = terminalStatus == OrderStatus.Confirmed ? ConfirmRoute(orderId) : CancelRoute(orderId);
                using var closed = await api.SendAsync(HttpMethod.Post, route, token, ct);
                closeBody = await ReadOrderJsonAsync(closed, HttpStatusCode.OK, ct);
                terminalActor = user;
                terminalCorrelation = ReadCorrelation(closed);
            }

            var committed = await CaptureOrderWriteStateAsync(db, ct);
            clock.UtcNow = order.ExpiresAtUtc.AddMinutes(1);
            foreach (var (status, route) in new[]
            {
                (OrderStatus.Confirmed, ConfirmRoute(orderId)), (OrderStatus.Cancelled, CancelRoute(orderId))
            })
            {
                using var repeated = await api.SendAsync(HttpMethod.Post, route, token, ct);
                if (status == terminalStatus)
                {
                    Assert.True(JsonElement.DeepEquals(closeBody!.Value, await ReadOrderJsonAsync(repeated, HttpStatusCode.OK, ct)));
                }
                else
                {
                    await AssertOrderProblemAsync(repeated, HttpStatusCode.Conflict, "order-state-conflict", ct);
                }
            }

            using var replay = await SubmitOrderAsync(api, storeId, token, ct, key, reverse: true);
            var current = await ReadOrderJsonAsync(replay, HttpStatusCode.OK, ct);
            Assert.Equal("true", Assert.Single(replay.Headers.GetValues(CreateOrderRequest.ReplayHeader)));
            Assert.Equal(created.Headers.Location, replay.Headers.Location);
            var saved = await db.Orders.AsNoTracking().SingleAsync(row => row.Id == orderId, ct);
            Assert.Equal((terminalStatus, (DateTime?)closedAt, terminalActor.UserId), (saved.Status, saved.ClosedAtUtc, saved.ClosedByUserId));
            var state = terminalStatus.ToString().ToLowerInvariant();
            Assert.Equal(state, current.GetProperty("status").GetString());
            Assert.Equal(closedAt, current.GetProperty("closedAt").GetDateTime());
            Assert.Equal(storeId, current.GetProperty("storeId").GetGuid());
            Assert.Equal("USD", current.GetProperty("currency").GetString());
            Assert.Equal(18.75m, current.GetProperty("totalAmount").GetDecimal());
            foreach (var field in new[] { "id", "createdAt", "expiresAt", "items" })
            {
                Assert.True(JsonElement.DeepEquals(opening.GetProperty(field), current.GetProperty(field)));
            }

            foreach (var path in new[] { $"{OrdersRoute}/{orderId:D}", created.Headers.Location!.OriginalString })
            {
                using var detail = await api.SendAsync(HttpMethod.Get, path, token, ct);
                Assert.True(JsonElement.DeepEquals(current, await ReadOrderJsonAsync(detail, HttpStatusCode.OK, ct)));
            }

            var listPath = $"{OrdersRoute}?storeId={storeId:D}&status=";
            Assert.Equal(orderId, Assert.Single(OrderIds((await ReadOrderPageAsync(api, listPath + state, token, ct)).Items)));
            Assert.Empty((await ReadOrderPageAsync(api, listPath + "reserved", token, ct)).Items);
            using var report = await api.SendAsync(HttpMethod.Post, SummaryRoute, token, ct,
                new { storeIds = new[] { storeId }, from = order.CreatedAtUtc, to = order.CreatedAtUtc.AddDays(1) });
            var summary = Assert.Single((await ReadOrderJsonAsync(report, HttpStatusCode.OK, ct)).EnumerateArray());
            Assert.Equal(new[] { "cancelled", "confirmed", "expired", "pending", "storeId" }, JsonFields(summary));
            Assert.Equal(storeId, summary.GetProperty("storeId").GetGuid());
            foreach (var field in new[] { "pending", "confirmed", "cancelled", "expired" })
            {
                Assert.Equal(field == state ? 1 : 0, summary.GetProperty(field).GetInt32());
            }

            Assert.Equal(new[] { "closedAt", "createdAt", "currency", "expiresAt", "id", "items", "status", "storeId", "totalAmount" },
                JsonFields(current));
            Assert.All(current.GetProperty("items").EnumerateArray(), item =>
                Assert.Equal(new[] { "lineTotal", "productId", "quantity", "sku", "unitPrice" }, JsonFields(item)));
            Assert.NotEqual(Guid.Empty, terminalCorrelation);
            var expected = new[] { reserved, new OrderEventDetails(2, terminalType, closedAt, terminalActor, terminalCorrelation) };
            var history = await ReadOrderEventsAsync(api, orderId, token, ct);
            Assert.Equal(expected, history.Events);
            Assert.Equal(2, await db.OrderEvents.CountAsync(ct));
            Assert.Equal(committed, await CaptureOrderWriteStateAsync(db, ct));

            var events = await db.OutboxEvents.AsNoTracking().Where(row => row.OrderId == orderId).ToDictionaryAsync(row => row.EventType, ct);
            Assert.Equal(2, events.Count);
            var terminalTimeField = terminalStatus switch
            {
                OrderStatus.Confirmed => "confirmedAt",
                OrderStatus.Cancelled => "cancelledAt",
                _ => "expiredAt"
            };
            AssertOrderOutboxContract(events[reserved.EventType], reserved, orderId, storeId, "expiresAt", order.ExpiresAtUtc);
            AssertOrderOutboxContract(events[terminalType], expected[1], orderId, storeId, terminalTimeField, closedAt);

            var movements = await db.InventoryMovements.AsNoTracking().Where(row => row.OrderId == orderId).ToArrayAsync(ct);
            Assert.Equal(2, movements.Count(movement => movement.EventId == events[reserved.EventType].EventId &&
                movement.Kind == InventoryMovementKind.Reserve && movement.CorrelationId == reserved.CorrelationId));
            Assert.Equal(2, movements.Count(movement => movement.EventId == events[terminalType].EventId &&
                movement.Kind != InventoryMovementKind.Reserve && movement.CorrelationId == terminalCorrelation));
            Assert.Equal(4, movements.Length);

            var published = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE retailflow.outbox_events SET attempt_count = 1, published_at = occurred_at WHERE order_id = {orderId}
                """, ct);
            Assert.Equal(2, published);
            Assert.Equal(expected, (await ReadOrderEventsAsync(api, orderId, token, ct)).Events);
        }, clock);
    }

    [Fact]
    public Task OrderEventHistoryUsesCurrentStoreReadPermissions() => RunAsync(async (db, api, ct) =>
    {
        var (orderId, storeId, _) = await SeedReservedOrderAsync(db, api, ct);
        var store = await db.Stores.SingleAsync(row => row.Id == storeId, ct);
        var otherStore = MakeStore("OTHER-HISTORY");
        var viewer = User("history-viewer");
        var outsider = User("history-outsider");
        var admin = User("history-admin", isAdmin: true);
        db.AddRange(otherStore, viewer, outsider, admin, Membership(viewer, store, StoreRoles.Viewer),
            Membership(outsider, otherStore, StoreRoles.Manager));
        await db.SaveChangesAsync(ct);
        var route = $"/api/v1/orders/{orderId:D}/events";
        var viewerToken = api.Token(viewer.IdentitySubject);
        var adminToken = api.Token(admin.IdentitySubject, mfa: true);

        using var anonymous = await api.SendAsync(HttpMethod.Get, route, null, ct);
        await AssertContractProblemAsync(anonymous, HttpStatusCode.Unauthorized, ct);
        using var denied = await api.SendAsync(HttpMethod.Get, route, api.Token(outsider.IdentitySubject), ct);
        await AssertContractProblemAsync(denied, HttpStatusCode.NotFound, ct);
        using var missing = await api.SendAsync(HttpMethod.Get, $"/api/v1/orders/{Guid.NewGuid():D}/events", adminToken, ct);
        await AssertContractProblemAsync(missing, HttpStatusCode.NotFound, ct);
        Assert.Equal(OrderReserved.EventType, Assert.Single((await ReadOrderEventsAsync(api, orderId, viewerToken, ct)).Events).EventType);

        store.SetActive(false, CreatedAt.AddMinutes(1));
        await db.SaveChangesAsync(ct);
        using var inactiveStore = await api.SendAsync(HttpMethod.Get, route, viewerToken, ct);
        await AssertContractProblemAsync(inactiveStore, HttpStatusCode.NotFound, ct);
        Assert.Single((await ReadOrderEventsAsync(api, orderId, adminToken, ct)).Events);
    });

    private static async Task<OrderEventHistory> ReadOrderEventsAsync(PolicyApi api, Guid orderId, string token, CancellationToken ct)
    {
        using var response = await api.SendAsync(HttpMethod.Get, $"/api/v1/orders/{orderId:D}/events", token, ct);
        var body = await ReadOrderJsonAsync(response, HttpStatusCode.OK, ct);
        Assert.Equal(new[] { "events", "orderId" }, JsonFields(body));
        Assert.All(body.GetProperty("events").EnumerateArray(), transition =>
        {
            Assert.Equal(new[] { "actor", "correlationId", "eventType", "occurredAt", "sequence" }, JsonFields(transition));
            Assert.Equal(new[] { "kind", "processName", "userId" }, JsonFields(transition.GetProperty("actor")));
        });
        return Assert.IsType<OrderEventHistory>(body.Deserialize<OrderEventHistory>(JsonSerializerOptions.Web));
    }

    private static async Task<JsonElement> ReadOrderJsonAsync(HttpResponseMessage response, HttpStatusCode status, CancellationToken ct)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return body.RootElement.Clone();
    }

    private static IEnumerable<string> JsonFields(JsonElement element) =>
        element.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal);

    private static void AssertOrderOutboxContract(OutboxEvent message, OrderEventDetails history, Guid orderId, Guid storeId,
        string timestampField, DateTime expectedTimestamp)
    {
        Assert.NotEqual(Guid.Empty, message.EventId);
        Assert.Equal((orderId, orderId, storeId, history.EventType, 1, history.OccurredAt, history.OccurredAt),
            (message.AggregateId, message.OrderId, message.StoreId, message.EventType, message.SchemaVersion, message.CreatedAtUtc,
                message.DispatchAfterAtUtc));
        using var json = JsonDocument.Parse(message.Payload);
        var payload = json.RootElement;
        var fields = new List<string> { "orderId", "storeId", "correlationId", timestampField };
        if (history.Actor.UserId is { } actorId)
        {
            fields.Add("actorUserId");
            Assert.Equal(actorId, payload.GetProperty("actorUserId").GetGuid());
        }

        Assert.Equal(fields.Order(StringComparer.Ordinal), JsonFields(payload));
        Assert.Equal(orderId, payload.GetProperty("orderId").GetGuid());
        Assert.Equal(storeId, payload.GetProperty("storeId").GetGuid());
        Assert.Equal(history.CorrelationId, payload.GetProperty("correlationId").GetGuid());
        Assert.Equal(expectedTimestamp, payload.GetProperty(timestampField).GetDateTime());
        Assert.Equal(DateTimeKind.Utc, payload.GetProperty(timestampField).GetDateTime().Kind);
    }

    private static Guid ReadCorrelation(HttpResponseMessage response) =>
        Guid.Parse(Assert.Single(response.Headers.GetValues("X-Correlation-ID")));
}
