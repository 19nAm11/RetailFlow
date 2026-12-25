using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RetailFlow.Api.Orders;
using RetailFlow.Application.Access;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using RetailFlow.Infrastructure.Persistence;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    private static readonly Guid OrderFirstProduct = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid OrderLastProduct = Guid.Parse("00000000-0000-0000-0000-000000000002");

    [Fact]
    public Task CreateOrderReturnsCommittedDetailsAndReplaysWithoutReservingTwice() => RunAsync(async (db, api, ct) =>
    {
        var (storeId, subject) = await SeedOrderCreationAsync(db, ct);
        var token = api.Token(subject);
        using var metrics = new MessagingMetricProbe();
        using var response = await SubmitOrderAsync(api, storeId, token, ct, key: "cart-123");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("false", Assert.Single(response.Headers.GetValues(CreateOrderRequest.ReplayHeader)));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var orderId = body.RootElement.GetProperty("id").GetGuid();
        var location = $"/api/v1/stores/{storeId:D}/orders/{orderId:D}";
        Assert.Equal(location, response.Headers.Location?.OriginalString);
        Assert.Equal("reserved", body.RootElement.GetProperty("status").GetString());
        Assert.Equal("USD", body.RootElement.GetProperty("currency").GetString());
        Assert.Equal(18.75m, body.RootElement.GetProperty("totalAmount").GetDecimal());
        Assert.Equal(new[] { 2.25m, 4.75m },
            body.RootElement.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("unitPrice").GetDecimal()));

        // These reads use a separate database connection after receiving the HTTP status.
        var order = await db.Orders.AsNoTracking().SingleAsync(ct);
        Assert.Equal(orderId, order.Id);
        Assert.Equal(2, order.Items.Count);
        var reservations = await db.StockReservations.AsNoTracking().OrderBy(row => row.ProductId).ToListAsync(ct);
        Assert.Equal(new[] { 2, 3 }, reservations.Select(row => row.Quantity));
        Assert.All(reservations, row => Assert.Equal((orderId, storeId, StockReservationState.Active),
            (row.OrderId, row.StoreId, row.State)));
        var message = await db.OutboxEvents.AsNoTracking().SingleAsync(ct);
        Assert.Equal((OrderReserved.EventType, orderId, storeId, 1), (message.EventType, message.OrderId, message.StoreId, message.SchemaVersion));
        var payload = JsonSerializer.Deserialize<OrderReserved>(message.Payload, JsonSerializerOptions.Web);
        Assert.Equal(new OrderReserved(orderId, storeId, order.CreatedByUserId,
            Guid.Parse(Assert.Single(response.Headers.GetValues("X-Correlation-ID"))), order.ExpiresAtUtc), payload);

        using var replay = await SubmitOrderAsync(api, storeId, token, ct, key: "cart-123", reverse: true);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(location, replay.Headers.Location?.OriginalString);
        Assert.Equal("true", Assert.Single(replay.Headers.GetValues(CreateOrderRequest.ReplayHeader)));
        Assert.Equal(await response.Content.ReadAsStringAsync(ct), await replay.Content.ReadAsStringAsync(ct));
        using var detail = await api.SendAsync(HttpMethod.Get, location, token, ct);
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        Assert.Equal(await response.Content.ReadAsStringAsync(ct), await detail.Content.ReadAsStringAsync(ct));

        using var conflict = await SubmitOrderAsync(api, storeId, token, ct, key: "cart-123", lastQuantity: 4);
        await AssertOrderProblemAsync(conflict, HttpStatusCode.Conflict, "idempotency-conflict", ct);
        Assert.Equal(3, metrics.TotalSamples("retailflow.order.reservations"));
        Assert.Equal(1d, metrics.Sum("retailflow.order.reservations", ("outcome", "reserved")));
        Assert.Equal(1d, metrics.Sum("retailflow.order.reservations", ("outcome", "replayed")));
        Assert.Equal(1d, metrics.Sum("retailflow.order.reservations", ("outcome", "key_conflict")));
        Assert.Equal(1, await db.Orders.CountAsync(ct));
        Assert.Equal(1, await db.OutboxEvents.CountAsync(ct));
        Assert.Equal(2, await db.InventoryMovements.CountAsync(ct));
        Assert.Equal(new[] { 2, 3 }, await db.Inventory.OrderBy(row => row.ProductId).Select(row => row.Reserved).ToArrayAsync(ct));
    });

    [Theory]
    [InlineData("short-stock", HttpStatusCode.Conflict, "insufficient-stock")]
    [InlineData("missing-balance", HttpStatusCode.Conflict, "insufficient-stock")]
    [InlineData("inactive-product", HttpStatusCode.BadRequest, "validation-failed")]
    [InlineData("unknown-product", HttpStatusCode.BadRequest, "validation-failed")]
    [InlineData("inactive-store", HttpStatusCode.Forbidden, "forbidden")]
    [InlineData("viewer", HttpStatusCode.Forbidden, "forbidden")]
    public Task CreateOrderRejectsIneligibleCartsAndLeavesNoPartialState(string fixture, HttpStatusCode status, string code) =>
        RunAsync(async (db, api, ct) =>
        {
            var (storeId, subject) = await SeedOrderCreationAsync(db, ct, fixture);
            var baseline = await ReadOrderInventoryAsync(db, ct);
            using var metrics = new MessagingMetricProbe();
            using var rejected = await SubmitOrderAsync(api, storeId, api.Token(subject), ct, key: "unavailable-cart",
                lastProduct: fixture == "unknown-product" ? Guid.NewGuid() : null);

            await AssertOrderProblemAsync(rejected, status, code, ct);
            Assert.Equal(code == "insufficient-stock" ? 1d : 0d,
                metrics.Sum("retailflow.order.reservations", ("outcome", "stock_rejected")));
            Assert.Equal(0d, metrics.Sum("retailflow.order.reservations", ("outcome", "reserved")));
            await AssertNoOrderStateAsync(db, baseline, ct);
        });

    [Fact]
    public Task CreateOrderChecksStorePermissionBeforeClaimingAKey() => RunAsync(async (db, api, ct) =>
    {
        var (storeId, subject) = await SeedOrderCreationAsync(db, ct);
        var otherStore = MakeStore("OTHER");
        db.Stores.Add(otherStore);
        await db.SaveChangesAsync(ct);
        var baseline = await ReadOrderInventoryAsync(db, ct);
        using var metrics = new MessagingMetricProbe();
        using var denied = await SubmitOrderAsync(api, otherStore.Id, api.Token(subject), ct, key: "cross-store");
        using var unauthenticated = await SubmitOrderAsync(api, storeId, null, ct, key: "anonymous");
        using var missingKey = await SubmitOrderAsync(api, storeId, api.Token(subject), ct, key: null);

        await AssertOrderProblemAsync(denied, HttpStatusCode.Forbidden, "forbidden", ct);
        await AssertOrderProblemAsync(unauthenticated, HttpStatusCode.Unauthorized, "authentication-required", ct);
        await AssertOrderProblemAsync(missingKey, HttpStatusCode.BadRequest, "invalid-idempotency-key", ct);
        Assert.Equal(0, metrics.TotalSamples("retailflow.order.reservations"));
        await AssertNoOrderStateAsync(db, baseline, ct);
    });

    [Fact]
    public Task StoreDisabledAfterAuthorizationRejectsOrderAndReleasesTheKey() => RunAsync(async (db, api, ct) =>
    {
        const string key = "store-closing";
        var (storeId, subject) = await SeedOrderCreationAsync(db, ct);
        var token = api.Token(subject);
        var baseline = await ReadOrderInventoryAsync(db, ct);
        await using var admin = new NpgsqlConnection(db.Database.GetConnectionString());
        await admin.OpenAsync(ct);
        await using var transaction = await admin.BeginTransactionAsync(ct);
        await using var disable = new NpgsqlCommand("UPDATE retailflow.stores SET is_active = false WHERE id = $1", admin, transaction);
        disable.Parameters.AddWithValue(storeId);
        Assert.Equal(1, await disable.ExecuteNonQueryAsync(ct));

        // Authorization can still read the committed active store. The order must check again under its share lock.
        var pending = SubmitOrderAsync(api, storeId, token, ct, key);
        try
        {
            await PostgreSqlTestDatabase.WaitForBlockedStatementsAsync(db, "SELECT is_active AS", ct);
            Assert.False(pending.IsCompleted);
        }
        finally
        {
            await transaction.CommitAsync(ct);
            await pending;
        }

        using var denied = await pending;
        await AssertOrderProblemAsync(denied, HttpStatusCode.Forbidden, "forbidden", ct);
        await AssertNoOrderStateAsync(db, baseline, ct);

        Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE retailflow.stores SET is_active = true WHERE id = {storeId}", ct));
        using var retry = await SubmitOrderAsync(api, storeId, token, ct, key);
        var order = await AssertSubmissionAsync(retry, storeId, replay: false, ct);
        await AssertOnlyOrderBindingAsync(db, storeId, order.GetProperty("id").GetGuid(), key, ct);
    });

    [Fact]
    public Task CreateOrderReturnsAnErrorAndRollsBackWhenCommitFails() => RunAsync(async (db, api, ct) =>
    {
        var (storeId, subject) = await SeedOrderCreationAsync(db, ct);
        var baseline = await ReadOrderInventoryAsync(db, ct);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION retailflow.reject_order_test_commit() RETURNS trigger
            LANGUAGE plpgsql AS $reject$
            BEGIN
                IF EXISTS (SELECT 1 FROM retailflow.orders WHERE id = NEW.order_id)
                    AND (SELECT count(*) FROM retailflow.order_items WHERE order_id = NEW.order_id) = 2
                    AND (SELECT count(*) FROM retailflow.stock_reservations WHERE order_id = NEW.order_id) = 2
                    AND (SELECT count(*) FROM retailflow.inventory_movements WHERE order_id = NEW.order_id) = 2
                    AND (SELECT sum(reserved) FROM retailflow.inventory WHERE store_id = NEW.store_id) = 5
                    AND EXISTS (SELECT 1 FROM retailflow.outbox_events
                        WHERE order_id = NEW.order_id AND event_type = 'order.reserved') THEN
                    RAISE EXCEPTION 'Injected deferred order failure' USING ERRCODE = '23514';
                END IF;
                RETURN NEW;
            END;
            $reject$;
            CREATE CONSTRAINT TRIGGER tr_reject_order_test_commit
                AFTER UPDATE ON retailflow.idempotency_records
                DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION retailflow.reject_order_test_commit();
            """, ct);

        var token = api.Token(subject);
        using var metrics = new MessagingMetricProbe();
        using var rejected = await SubmitOrderAsync(api, storeId, token, ct, key: "deferred-failure");
        await AssertOrderProblemAsync(rejected, HttpStatusCode.InternalServerError, "internal-error", ct);
        Assert.Equal(1d, metrics.Sum("retailflow.order.reservations", ("outcome", "error")));
        Assert.Equal(0d, metrics.Sum("retailflow.order.reservations", ("outcome", "reserved")));
        Assert.DoesNotContain("Injected deferred order failure", await rejected.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
        await AssertNoOrderStateAsync(db, baseline, ct);

        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER tr_reject_order_test_commit ON retailflow.idempotency_records", ct);
        using var retry = await SubmitOrderAsync(api, storeId, token, ct, key: "deferred-failure");
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.Equal("false", Assert.Single(retry.Headers.GetValues(CreateOrderRequest.ReplayHeader)));
        Assert.Equal(1, await db.Orders.CountAsync(ct));
    });

    private static async Task<(Guid StoreId, string Subject)> SeedOrderCreationAsync(RetailFlowDbContext db, CancellationToken ct,
        string? fixture = null, int onHand = 10)
    {
        var store = MakeStore("ORDERS");
        store.SetActive(fixture != "inactive-store", CreatedAt);
        var actor = User("order-associate");
        var first = new Product(OrderFirstProduct, "FIRST", "First", null, 2.25m, CreatedAt);
        var last = new Product(OrderLastProduct, "LAST", "Last", null, 4.75m, CreatedAt);
        last.SetActive(fixture != "inactive-product", CreatedAt);
        db.AddRange(store, actor, Membership(actor, store, fixture == "viewer" ? StoreRoles.Viewer : StoreRoles.Associate),
            first, last, new InventoryBalance(store.Id, first.Id, CreatedAt, onHand: onHand));
        if (fixture != "missing-balance")
        {
            db.Inventory.Add(new InventoryBalance(store.Id, last.Id, CreatedAt, onHand: fixture == "short-stock" ? 2 : onHand));
        }

        await db.SaveChangesAsync(ct);
        return (store.Id, actor.IdentitySubject);
    }

    private static Task<HttpResponseMessage> SubmitOrderAsync(PolicyApi api, Guid storeId, string? token, CancellationToken ct,
        string? key, bool reverse = false, int lastQuantity = 3, Guid? lastProduct = null)
    {
        var lines = new[]
        {
            new { productId = lastProduct ?? OrderLastProduct, quantity = lastQuantity },
            new { productId = OrderFirstProduct, quantity = 2 }
        };
        return api.SendAsync(HttpMethod.Post, CreateOrderRequest.Route, token, ct,
            new { storeId, items = reverse ? lines.Reverse().ToArray() : lines }, idempotencyKey: key);
    }

    private static async Task AssertOrderProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code, CancellationToken ct)
    {
        await AssertContractProblemAsync(response, status, ct, code);
        Assert.Null(response.Headers.Location);
        Assert.False(response.Headers.Contains(CreateOrderRequest.ReplayHeader));
    }

    private static Task<List<OrderInventoryState>> ReadOrderInventoryAsync(RetailFlowDbContext db, CancellationToken ct) =>
        db.Inventory.AsNoTracking().OrderBy(row => row.ProductId)
            .Select(row => new OrderInventoryState(row.ProductId, row.OnHand, row.Reserved, row.UpdatedAtUtc)).ToListAsync(ct);

    private static async Task AssertNoOrderStateAsync(RetailFlowDbContext db, List<OrderInventoryState> baseline, CancellationToken ct)
    {
        Assert.Equal(baseline, await ReadOrderInventoryAsync(db, ct));
        Assert.False(await db.Orders.AnyAsync(ct));
        Assert.False(await db.OrderEvents.AnyAsync(ct));
        Assert.False(await db.Set<OrderItem>().AnyAsync(ct));
        Assert.False(await db.StockReservations.AnyAsync(ct));
        Assert.False(await db.InventoryMovements.AnyAsync(ct));
        Assert.False(await db.OutboxEvents.AnyAsync(ct));
        Assert.False(await db.IdempotencyRecords.AnyAsync(ct));
    }

    private sealed record OrderInventoryState(Guid ProductId, int OnHand, int Reserved, DateTime UpdatedAtUtc);
}
