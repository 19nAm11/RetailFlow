using System.Data;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RetailFlow.Api.Orders;
using RetailFlow.Application.Access;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Infrastructure.Persistence;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Fact]
    public Task OrderKeyBelongsToTheCallerAndChangingTheStoreConflicts() => RunAsync(async (db, api, ct) =>
    {
        var (storeId, subject) = await SeedOrderCreationAsync(db, ct);
        var caller = await db.UserAccounts.SingleAsync(user => user.IdentitySubject == subject, ct);
        var otherCaller = User("other-associate");
        var otherStore = MakeStore("SECOND");
        db.AddRange(otherCaller, otherStore, Membership(otherCaller, otherStore, StoreRoles.Associate),
            Membership(caller, otherStore, StoreRoles.Associate),
            new InventoryBalance(otherStore.Id, OrderFirstProduct, CreatedAt, onHand: 10),
            new InventoryBalance(otherStore.Id, OrderLastProduct, CreatedAt, onHand: 10));
        await db.SaveChangesAsync(ct);

        var key = "caller-scope";
        using var created = await SubmitOrderAsync(api, storeId, api.Token(subject), ct, key);
        using var changedStore = await SubmitOrderAsync(api, otherStore.Id, api.Token(subject), ct, key);
        using var independent = await SubmitOrderAsync(api, otherStore.Id, api.Token(otherCaller.IdentitySubject), ct, key);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        await AssertOrderProblemAsync(changedStore, HttpStatusCode.Conflict, "idempotency-conflict", ct);
        Assert.Equal(HttpStatusCode.Created, independent.StatusCode);
        Assert.NotEqual(created.Headers.Location, independent.Headers.Location);
        var claims = await db.IdempotencyRecords.AsNoTracking().ToListAsync(ct);
        Assert.Equal(2, claims.Count);
        Assert.Contains(claims, row => row.ActorUserId == caller.Id && row.StoreId == storeId);
        Assert.Contains(claims, row => row.ActorUserId == otherCaller.Id && row.StoreId == otherStore.Id);
        Assert.All(claims, row => Assert.Equal((key, OrderCreationRequestHash.Operation), (row.IdempotencyKey, row.Operation)));
    });

    [Fact]
    public Task SameKeyReplaysIdenticalBodyAndRejectsChangedProductWithoutReplacingTheBinding() => RunAsync(async (db, api, ct) =>
    {
        const string key = "repeat-cart";
        var (storeId, subject) = await SeedOrderCreationAsync(db, ct);
        var token = api.Token(subject);
        var alternate = new Product(SeedId.Product("ALTERNATE"), "ALTERNATE", "Alternative", null, 4.75m, CreatedAt);
        db.AddRange(alternate, new InventoryBalance(storeId, alternate.Id, CreatedAt, onHand: 10));
        await db.SaveChangesAsync(ct);

        var initial = await CaptureOrderWriteStateAsync(db, ct);
        using var missing = await SubmitOrderAsync(api, storeId, token, ct, key: null);
        await AssertOrderProblemAsync(missing, HttpStatusCode.BadRequest, "invalid-idempotency-key", ct);
        using var error = JsonDocument.Parse(await missing.Content.ReadAsByteArrayAsync(ct));
        Assert.Single(error.RootElement.GetProperty("errors").GetProperty("idempotencyKey").EnumerateArray());
        Assert.Equal(initial, await CaptureOrderWriteStateAsync(db, ct));

        using var first = await SubmitOrderAsync(api, storeId, token, ct, key);
        var created = await AssertSubmissionAsync(first, storeId, replay: false, ct);
        await AssertOnlyOrderBindingAsync(db, storeId, created.GetProperty("id").GetGuid(), key, ct);
        var committed = await CaptureOrderWriteStateAsync(db, ct);
        using var identical = await SubmitOrderAsync(api, storeId, token, ct, key);
        Assert.True(JsonElement.DeepEquals(created, await AssertSubmissionAsync(identical, storeId, replay: true, ct)));
        Assert.Equal(committed, await CaptureOrderWriteStateAsync(db, ct));

        // Changing only the product, with the same price and sufficient stock, is a distinct intent.
        using var changed = await SubmitOrderAsync(api, storeId, token, ct, key, lastProduct: alternate.Id);
        await AssertOrderProblemAsync(changed, HttpStatusCode.Conflict, "idempotency-conflict", ct);
        Assert.Equal(committed, await CaptureOrderWriteStateAsync(db, ct));
        using var original = await SubmitOrderAsync(api, storeId, token, ct, key, reverse: true);
        Assert.True(JsonElement.DeepEquals(created, await AssertSubmissionAsync(original, storeId, replay: true, ct)));
        Assert.Equal(committed, await CaptureOrderWriteStateAsync(db, ct));
        Assert.Equal(5, new[] { missing, first, identical, changed, original }.Select(ReadCorrelation).Distinct().Count());
    });

    [Fact]
    public Task TenByteIdenticalOrderSubmissionsReturnOneCreationAndNineReplays() =>
        RunConcurrentSubmissionsAsync(3, 3, HttpStatusCode.Created, HttpStatusCode.OK, reorder: false);

    [Theory]
    [InlineData(3, 3, HttpStatusCode.Created, HttpStatusCode.OK)]
    [InlineData(3, 4, HttpStatusCode.Created, HttpStatusCode.Conflict)]
    [InlineData(11, 3, HttpStatusCode.Conflict, HttpStatusCode.OK)]
    [InlineData(3, 3, HttpStatusCode.InternalServerError, HttpStatusCode.OK)]
    public Task TenConcurrentOrdersWithTheSameKeyCommitAndReserveOnce(int firstQuantity, int retryQuantity,
        HttpStatusCode firstStatus, HttpStatusCode duplicateStatus) =>
        RunConcurrentSubmissionsAsync(firstQuantity, retryQuantity, firstStatus, duplicateStatus, reorder: true);

    private Task RunConcurrentSubmissionsAsync(int firstQuantity, int retryQuantity,
        HttpStatusCode firstStatus, HttpStatusCode duplicateStatus, bool reorder) => RunAsync(async (db, api, ct) =>
    {
        const int retryCount = 9;
        const string key = "concurrent-key";
        var (storeId, subject) = await SeedOrderCreationAsync(db, ct);
        var token = api.Token(subject);
        var baseline = await ReadOrderInventoryAsync(db, ct);
        var injectFailure = firstStatus == HttpStatusCode.InternalServerError;
        if (injectFailure)
        {
            await db.Database.ExecuteSqlRawAsync("""
                CREATE SEQUENCE retailflow.test_order_claim_completions;
                CREATE FUNCTION retailflow.fail_first_test_order_claim() RETURNS trigger
                LANGUAGE plpgsql AS $fail$
                BEGIN
                    IF nextval('retailflow.test_order_claim_completions') = 1
                        AND EXISTS (SELECT 1 FROM retailflow.orders WHERE id = NEW.order_id)
                        AND (SELECT count(*) FROM retailflow.stock_reservations WHERE order_id = NEW.order_id) = 2
                        AND (SELECT sum(reserved) FROM retailflow.inventory WHERE store_id = NEW.store_id) = 5
                        AND EXISTS (SELECT 1 FROM retailflow.outbox_events WHERE order_id = NEW.order_id) THEN
                        RAISE EXCEPTION 'Test failure after staging the first order' USING ERRCODE = '23514';
                    END IF;
                    RETURN NEW;
                END;
                $fail$;
                CREATE TRIGGER tr_fail_first_test_order_claim
                    BEFORE UPDATE ON retailflow.idempotency_records
                    FOR EACH ROW EXECUTE FUNCTION retailflow.fail_first_test_order_claim();
                """, ct);
        }

        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await using var blockReservation = new NpgsqlCommand("""
            SELECT 1 FROM retailflow.inventory WHERE store_id = $1 AND product_id = $2 FOR NO KEY UPDATE
            """, connection, transaction);
        blockReservation.Parameters.AddWithValue(storeId);
        blockReservation.Parameters.AddWithValue(OrderFirstProduct);
        Assert.Equal(1, await blockReservation.ExecuteScalarAsync(ct));

        var requests = new List<Task<HttpResponseMessage>>
        {
            SubmitOrderAsync(api, storeId, token, ct, key, lastQuantity: firstQuantity)
        };
        HttpResponseMessage[] responses = [];
        try
        {
            try
            {
                await PostgreSqlTestDatabase.WaitForBlockedStatementsAsync(db, "UPDATE retailflow.inventory", ct);
                requests.AddRange(Enumerable.Range(0, retryCount).Select(index =>
                    SubmitOrderAsync(api, storeId, token, ct, key, reverse: reorder && index % 2 == 0, lastQuantity: retryQuantity)));

                await PostgreSqlTestDatabase.WaitForBlockedStatementsAsync(db, "INSERT INTO retailflow.idempotency_records", ct, retryCount);
                Assert.All(requests, request => Assert.False(request.IsCompleted));
                await AssertNoOrderStateAsync(db, baseline, ct);
            }
            finally
            {
                await transaction.CommitAsync(ct);
                responses = await Task.WhenAll(requests);
            }

            var original = responses[0];
            Assert.Equal(firstStatus, original.StatusCode);
            if (firstStatus == HttpStatusCode.Conflict)
            {
                await AssertOrderProblemAsync(original, firstStatus, "insufficient-stock", ct);
            }
            else if (injectFailure)
            {
                await AssertOrderProblemAsync(original, firstStatus, "internal-error", ct);
                var completions = await db.Database.SqlQueryRaw<long>(
                    """SELECT last_value AS "Value" FROM retailflow.test_order_claim_completions""").SingleAsync(ct);
                Assert.Equal(2, completions);
            }

            var winner = Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Created);
            Assert.Equal(retryCount + 1, responses.Select(ReadCorrelation).Distinct().Count());
            var order = await AssertSubmissionAsync(winner, storeId, replay: false, ct);
            var committedBody = await winner.Content.ReadAsStringAsync(ct);
            var duplicates = responses.Skip(1).Where(response => response != winner).ToArray();
            Assert.Equal(firstStatus == HttpStatusCode.Created ? retryCount : retryCount - 1, duplicates.Length);
            foreach (var duplicate in duplicates)
            {
                Assert.Equal(duplicateStatus, duplicate.StatusCode);
                if (duplicateStatus == HttpStatusCode.Conflict)
                {
                    await AssertOrderProblemAsync(duplicate, duplicateStatus, "idempotency-conflict", ct);
                }
                else
                {
                    await AssertSubmissionAsync(duplicate, storeId, replay: true, ct);
                    Assert.Equal(winner.Headers.Location, duplicate.Headers.Location);
                    Assert.Equal(committedBody, await duplicate.Content.ReadAsStringAsync(ct));
                }
            }

            await AssertOnlyOrderBindingAsync(db, storeId, order.GetProperty("id").GetGuid(), key, ct);
        }
        finally
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }
        }
    });

    private static async Task<JsonElement> AssertSubmissionAsync(HttpResponseMessage response, Guid storeId,
        bool replay, CancellationToken ct)
    {
        var body = await HttpContract.SuccessAsync(response, replay ? HttpStatusCode.OK : HttpStatusCode.Created, ct);
        WireDto.Order(body);
        Assert.Equal(storeId, body.GetProperty("storeId").GetGuid());
        Assert.Equal("reserved", body.GetProperty("status").GetString());
        Assert.Equal(replay ? "true" : "false", Assert.Single(response.Headers.GetValues(CreateOrderRequest.ReplayHeader)));
        var orderId = body.GetProperty("id").GetGuid();
        Assert.Equal($"{StoreCollection}/{storeId}/orders/{orderId}", response.Headers.Location?.OriginalString);
        return body;
    }

    private static async Task AssertOnlyOrderBindingAsync(RetailFlowDbContext db, Guid storeId, Guid orderId, string key, CancellationToken ct)
    {
        Assert.Equal(2, await db.StockReservations.CountAsync(ct));
        Assert.Equal(2, await db.InventoryMovements.CountAsync(ct));
        await AssertStockInvariantsAsync(db, ct);
        var binding = await db.IdempotencyRecords.AsNoTracking().SingleAsync(ct);
        Assert.Equal(("completed", "orders.create", key, storeId, orderId, 201),
            (binding.Status, binding.Operation, binding.IdempotencyKey, binding.StoreId, binding.OrderId, binding.ResponseStatus));
        Assert.NotNull(binding.CompletedAtUtc);
        Assert.Equal(new[] { 2, 3 }, await db.StockReservations.AsNoTracking().OrderBy(row => row.ProductId)
            .Select(row => row.Item.Quantity).ToArrayAsync(ct));
        Assert.Equal(new[] { 2, 3 }, await db.InventoryMovements.OrderBy(row => row.ProductId)
            .Select(row => row.ReservedAfter - row.ReservedBefore).ToArrayAsync(ct));
        Assert.Equal(orderId, await db.Orders.Select(row => row.Id).SingleAsync(ct));
        Assert.Equal(orderId, await db.OrderEvents.Select(row => row.OrderId).SingleAsync(ct));
        Assert.Equal(orderId, await db.OutboxEvents.Select(row => row.OrderId).SingleAsync(ct));
        var balances = await db.Inventory.AsNoTracking().ToArrayAsync(ct);
        Assert.All(balances, row => Assert.Equal(10, row.OnHand));
        Assert.Equal(new[] { (OrderFirstProduct, 2), (OrderLastProduct, 3) },
            balances.Where(row => row.Reserved > 0).OrderBy(row => row.ProductId).Select(row => (row.ProductId, row.Reserved)));
    }
}
