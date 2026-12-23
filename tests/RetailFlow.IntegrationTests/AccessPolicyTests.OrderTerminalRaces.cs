using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RetailFlow.Application.Access;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Orders;
using RetailFlow.Infrastructure.Persistence;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Theory]
    [InlineData(OrderStatus.Confirmed, OrderStatus.Cancelled, 4201)]
    [InlineData(OrderStatus.Confirmed, OrderStatus.Confirmed, 4202)]
    [InlineData(OrderStatus.Cancelled, OrderStatus.Cancelled, 4203)]
    [InlineData(OrderStatus.Confirmed, OrderStatus.Expired, 4204)]
    [InlineData(OrderStatus.Cancelled, OrderStatus.Expired, 4205)]
    public Task TerminalOrderRacesCommitOneEffect(OrderStatus left, OrderStatus right, int seed)
    {
        var clock = new DatabaseClock();
        var gate = new OrderCommitGate();
        return RunAsync(async (db, api, ct) =>
        {
            // Balance the forced schedules so coverage never depends on which task the OS runs first.
            var random = new Random(seed);
            var schedules = Enumerable.Range(0, 12).Select(i => (RightFirst: i % 2 == 0, Ordered: i % 3 != 0)).ToArray();
            random.Shuffle(schedules);
            var initial = 3 * schedules.Length;
            var (storeId, subject) = await SeedOrderCreationAsync(db, ct, onHand: initial);
            var colleague = User("second-order-associate");
            db.AddRange(colleague, Membership(colleague, await db.Stores.SingleAsync(ct), StoreRoles.Associate));
            await db.SaveChangesAsync(ct);
            var token = api.Token(subject);
            var secondToken = api.Token(colleague.IdentitySubject);
            var stock = new StockAudit(db, storeId, initial, ct);
            var options = new DbContextOptionsBuilder<RetailFlowDbContext>();
            options.UseRetailFlowPostgres(db.Database.GetConnectionString()!);
            options.AddInterceptors(clock, gate);
            await using var workerDb = new RetailFlowDbContext(options.Options);
            var worker = new PostgresOrderClosure(workerDb, options.Options);

            for (var round = 0; round < schedules.Length; round++)
            {
                var (rightFirst, ordered) = schedules[round];
                var reverse = random.Next(2) == 0;
                var lead = random.Next(1, 1001);
                var lag = right == OrderStatus.Expired && !ordered ? random.Next(1, 1001) : 0;
                output.WriteLine($"seed={seed} round={round} rightFirst={rightFirst} ordered={ordered} reverse={reverse} leadUs={lead} lagUs={lag}");
                clock.UtcNow = new DateTime(2040, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(round);
                using var created = await SubmitOrderAsync(api, storeId, token, ct, $"terminal-{round}", reverse);
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                var id = await ReadOrderIdAsync(created, ct);
                var order = await db.Orders.AsNoTracking().SingleAsync(row => row.Id == id, ct);
                var opening = new OrderEventDetails(1, OrderReserved.EventType, order.CreatedAtUtc,
                    new OrderEventActor("user", order.CreatedByUserId, null), ReadCorrelation(created));
                await stock.OrderAsync(id, OrderStatus.Reserved, ReadCorrelation(created), order.CreatedByUserId);

                var manual = new Contender(left, order.CreatedByUserId, token);
                var before = order.ExpiresAtUtc.AddMicroseconds(-lead);
                clock.UtcNow = before;
                var due = order.ExpiresAtUtc.AddMicroseconds(lag);
                TerminalCommit result;
                if (right == OrderStatus.Expired)
                {
                    result = await RaceExpiryAsync(db, api, worker, gate, clock, order, manual, rightFirst, due, ct);
                }
                else
                {
                    var other = new Contender(right, colleague.Id, secondToken);
                    var (first, second) = rightFirst ? (other, manual) : (manual, other);
                    result = await RaceManualActionsAsync(db, api, id, first, second, ordered, ct);
                }

                var at = result.Status == OrderStatus.Expired ? due : before;
                Assert.Equal(at, result.ClosedAt);
                await AssertTerminalCommitAsync(db, api, token, order, opening, result, at, ct);
                await stock.OrderAsync(id, result.Status, result.Correlation, result.Actor);
                output.WriteLine($"committed={result.Status}");
            }
        }, clock, maxPoolSize: 10, testTimeout: TimeSpan.FromMinutes(2), configureServices: services =>
            services.ConfigureDbContext<RetailFlowDbContext>(builder => builder.AddInterceptors(gate)));
    }

    private sealed record Contender(OrderStatus Status, Guid Actor, string Token)
    {
        public string Route(Guid id) => Status == OrderStatus.Confirmed ? ConfirmRoute(id) : CancelRoute(id);
    }

    private sealed record TerminalCommit(OrderStatus Status, Guid? Actor, Guid Correlation, DateTime ClosedAt);

    private static async Task<TerminalCommit> RaceManualActionsAsync(RetailFlowDbContext db, PolicyApi api,
        Guid id, Contender first, Contender second, bool queue, CancellationToken ct)
    {
        var responses = await SendCompetingOrderActionsAsync(db, api, id, first.Token,
            first.Route(id), second.Route(id), ct, queue, second.Token);
        using var a = responses[0];
        using var b = responses[1];
        Assert.NotEqual(ReadCorrelation(a), ReadCorrelation(b));
        var firstWon = a.StatusCode == HttpStatusCode.OK;
        if (first.Status == second.Status)
        {
            Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
            Assert.Equal(await a.Content.ReadAsStringAsync(ct), await b.Content.ReadAsStringAsync(ct));
            // Both responses replay the same order. Only the committing request may own the audit trail.
            var correlation = await db.OrderEvents.Where(row => row.OrderId == id && row.Sequence == 2)
                .Select(row => row.CorrelationId).SingleAsync(ct);
            Assert.Contains(correlation, new Guid?[] { ReadCorrelation(a), ReadCorrelation(b) });
            firstWon = correlation == ReadCorrelation(a);
        }
        else
        {
            await AssertOrderProblemAsync(firstWon ? b : a, HttpStatusCode.Conflict, "order-state-conflict", ct);
        }

        if (queue)
        {
            Assert.True(firstWon);
        }
        return await ReadWinningActionAsync(id, firstWon ? first : second, firstWon ? a : b, ct);
    }

    private static async Task<TerminalCommit> ReadWinningActionAsync(Guid id, Contender action,
        HttpResponseMessage response, CancellationToken ct)
    {
        var body = await ReadOrderJsonAsync(response, HttpStatusCode.OK, ct);
        Assert.Equal(id, body.GetProperty("id").GetGuid());
        Assert.Equal(action.Status.ToString().ToLowerInvariant(), body.GetProperty("status").GetString());
        return new TerminalCommit(action.Status, action.Actor, ReadCorrelation(response), body.GetProperty("closedAt").GetDateTime());
    }

    private static async Task<TerminalCommit> RaceExpiryAsync(RetailFlowDbContext db, PolicyApi api,
        PostgresOrderClosure worker, OrderCommitGate gate, DatabaseClock clock, Order order, Contender manual,
        bool expiryFirst, DateTime due, CancellationToken ct)
    {
        var candidate = new OrderExpiryCandidate(order.Id, order.StoreId, order.ExpiresAtUtc);
        Task<HttpResponseMessage> SubmitAsync() => api.SendAsync(HttpMethod.Post, manual.Route(order.Id), manual.Token, ct);
        var pause = gate.PauseNextCommit();
        if (!expiryFirst)
        {
            var closing = SubmitAsync();
            try
            {
                await pause.Waiting.WaitAsync(TimeSpan.FromSeconds(10), ct);
                clock.UtcNow = due;
                Assert.Equal(OrderClosureOutcome.NotFound, await worker.ExpireAsync(candidate, ct)); // SKIP LOCKED
                Assert.False(closing.IsCompleted);
            }
            finally
            {
                pause.Open();
                await closing;
            }

            using var success = await closing;
            Assert.Equal(OrderClosureOutcome.InvalidState, await worker.ExpireAsync(candidate, ct));
            return await ReadWinningActionAsync(order.Id, manual, success, ct);
        }

        clock.UtcNow = due;
        var expiry = worker.ExpireAsync(candidate, ct);
        Task<HttpResponseMessage>? waiting = null;
        try
        {
            await pause.Waiting.WaitAsync(TimeSpan.FromSeconds(10), ct);
            waiting = SubmitAsync();
            await PostgreSqlTestDatabase.WaitForBlockedStatementsAsync(db, "SELECT * FROM retailflow.orders WHERE id", ct);
            Assert.False(waiting.IsCompleted);
        }
        finally
        {
            pause.Open();
            await expiry;
            if (waiting is not null)
            {
                await waiting;
            }
        }

        using var conflict = await waiting;
        Assert.Equal(OrderClosureOutcome.Closed, await expiry);
        await AssertOrderProblemAsync(conflict, HttpStatusCode.Conflict, "order-state-conflict", ct);
        var correlation = await db.OrderEvents.Where(row => row.OrderId == order.Id && row.Sequence == 2)
            .Select(row => row.CorrelationId).SingleAsync(ct);
        Assert.NotEqual(ReadCorrelation(conflict), correlation);
        Assert.Equal(OrderClosureOutcome.Closed, await worker.ExpireAsync(candidate, ct));
        return new TerminalCommit(OrderStatus.Expired, null, Assert.IsType<Guid>(correlation), due);
    }

    private static async Task AssertTerminalCommitAsync(RetailFlowDbContext db, PolicyApi api, string token,
        Order order, OrderEventDetails opening, TerminalCommit result, DateTime at, CancellationToken ct)
    {
        var saved = await db.Orders.AsNoTracking().SingleAsync(row => row.Id == order.Id, ct);
        Assert.Equal((result.Status, (DateTime?)at, result.Actor), (saved.Status, saved.ClosedAtUtc, saved.ClosedByUserId));
        Assert.Equal(order.ExpiresAtUtc, saved.ExpiresAtUtc);
        Assert.Equal(result.Status == OrderStatus.Expired, at >= order.ExpiresAtUtc);
        var holds = await db.StockReservations.AsNoTracking().Where(row => row.OrderId == order.Id)
            .OrderBy(row => row.ProductId).ToArrayAsync(ct);
        Assert.Equal(new[] { (OrderFirstProduct, 2), (OrderLastProduct, 3) }, holds.Select(row => (row.ProductId, row.Quantity)));
        var state = result.Status == OrderStatus.Confirmed ? StockReservationState.Consumed : StockReservationState.Released;
        Assert.All(holds, row => Assert.Equal((state, at), (row.State, row.ClosedAtUtc)));

        var (type, field) = result.Status switch
        {
            OrderStatus.Confirmed => (OrderConfirmed.EventType, "confirmedAt"),
            OrderStatus.Cancelled => (OrderCancelled.EventType, "cancelledAt"),
            OrderStatus.Expired => (OrderExpired.EventType, "expiredAt"),
            _ => throw new InvalidOperationException()
        };
        var actor = result.Actor.HasValue
            ? new OrderEventActor("user", result.Actor, null)
            : new OrderEventActor("worker", null, "order-expiry");
        var terminal = new OrderEventDetails(2, type, at, actor, result.Correlation);
        var history = await ReadOrderEventsAsync(api, order.Id, token, ct);
        Assert.Equal(new[] { opening, terminal }, history.Events);
        Assert.Equal(2, await db.OrderEvents.CountAsync(row => row.OrderId == order.Id, ct));
        var messages = await db.OutboxEvents.AsNoTracking().Where(row => row.OrderId == order.Id).ToDictionaryAsync(row => row.EventType, ct);
        Assert.Equal(2, messages.Count);
        AssertOrderOutboxContract(messages[opening.EventType], opening, order.Id, order.StoreId, "expiresAt", order.ExpiresAtUtc);
        AssertOrderOutboxContract(messages[type], terminal, order.Id, order.StoreId, field, at);
    }
}
