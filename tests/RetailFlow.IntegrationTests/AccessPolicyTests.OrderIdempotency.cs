using System.Data;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RetailFlow.Api.Orders;
using RetailFlow.Application.Access;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Inventory;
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

    [Theory]
    [InlineData(3, 3, HttpStatusCode.Created, HttpStatusCode.OK)]
    [InlineData(3, 4, HttpStatusCode.Created, HttpStatusCode.Conflict)]
    [InlineData(11, 3, HttpStatusCode.Conflict, HttpStatusCode.OK)]
    [InlineData(3, 3, HttpStatusCode.InternalServerError, HttpStatusCode.OK)]
    public Task TenConcurrentOrdersWithTheSameKeyCommitAndReserveOnce(int firstQuantity, int retryQuantity,
        HttpStatusCode firstStatus, HttpStatusCode duplicateStatus) => RunAsync(async (db, api, ct) =>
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
                    SubmitOrderAsync(api, storeId, token, ct, key, reverse: index % 2 == 0, lastQuantity: retryQuantity)));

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
            Assert.Equal("false", Assert.Single(winner.Headers.GetValues(CreateOrderRequest.ReplayHeader)));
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
                    Assert.Equal("true", Assert.Single(duplicate.Headers.GetValues(CreateOrderRequest.ReplayHeader)));
                    Assert.Equal(winner.Headers.Location, duplicate.Headers.Location);
                    Assert.Equal(committedBody, await duplicate.Content.ReadAsStringAsync(ct));
                }
            }

            using var body = JsonDocument.Parse(committedBody);
            var orderId = body.RootElement.GetProperty("id").GetGuid();
            var binding = await db.IdempotencyRecords.AsNoTracking().SingleAsync(ct);
            Assert.Equal(("completed", orderId, key), (binding.Status, binding.OrderId, binding.IdempotencyKey));
            Assert.Equal(orderId, (await db.Orders.AsNoTracking().SingleAsync(ct)).Id);
            Assert.Equal(new[] { 2, 3 }, await db.StockReservations.AsNoTracking().OrderBy(row => row.ProductId)
                .Select(row => row.Item.Quantity).ToArrayAsync(ct));
            Assert.Equal(new[] { 2, 3 }, await db.InventoryMovements.OrderBy(row => row.ProductId)
                .Select(row => row.ReservedAfter - row.ReservedBefore).ToArrayAsync(ct));
            Assert.Equal(orderId, (await db.OutboxEvents.AsNoTracking().SingleAsync(ct)).OrderId);
            Assert.Equal(new[] { 2, 3 }, await db.Inventory.OrderBy(row => row.ProductId).Select(row => row.Reserved).ToArrayAsync(ct));
        }
        finally
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }
        }
    });
}
