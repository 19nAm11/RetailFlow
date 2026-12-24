using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RetailFlow.Api.Http;
using RetailFlow.Application.Access;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using Xunit;
using static RetailFlow.IntegrationTests.ReservationLedger;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    private sealed record CartLine(Guid ProductId, int Quantity);
    private sealed record CartRequest(Guid StoreId, string Key, CartLine[] Items);
    private sealed record CartResult(CartRequest Cart, int? Status, string? Code, Guid? CorrelationId, Guid? OrderId,
        string? Failure, Guid[] UpdateOrder)
    {
        public bool Created => Failure is null && Status == 201;
        public bool Rejected => Failure is null && Status == 409 && Code == "insufficient-stock";
    }

    private sealed record CartCounts(long Orders, long Items, long Reservations, long Movements, long OrderEvents,
        long OutboxEvents, long IdempotencyKeys, long InvalidBalances);

    [Theory]
    [InlineData(1701)]
    [InlineData(4103)]
    public async Task OverlappingCartsAreAtomicAcrossStores(int seed)
    {
        const int poolSize = 24;
        const int simultaneousWriters = 8;
        var writers = new InventoryWriteProbe("UPDATE retailflow.inventory", simultaneousWriters);
        var diagnostics = new OrderReservationDiagnostics();
        var stores = new[] { MakeStore("NORTH"), MakeStore("SOUTH"), MakeStore("WEST") };
        var products = Enumerable.Range(1, 4).Select(i => new Product(
            Guid.Parse($"00000000-0000-0000-0000-{i:D12}"), $"CART-{i}", $"Product {i}", null, i * 1.25m, CreatedAt)).ToArray();
        int[][] quantities = [[80, 8, 14, 6], [80, 13, 5, 9], [80, 6, 9, 15]];
        var opening = stores.Select((store, i) => (store.Id, Stock: products.Select((p, j) =>
            new Stock(p.Id, p.Sku, quantities[i][j])).ToArray())).ToDictionary(row => row.Id, row => row.Stock);
        var requests = BuildCarts(seed, opening);
        CartResult[] results = [];
        InventoryBalance[] balances = [];
        CartCounts? counts = null;
        var reconciled = false;
        var phase = "setup";
        var failure = await Record.ExceptionAsync(() => RunAsync(async (db, api, ct) =>
        {
            var staff = User("cart-associate");
            db.Add(staff);
            db.Products.AddRange(products);
            foreach (var store in stores)
            {
                db.AddRange(store, Membership(staff, store, StoreRoles.Associate));
                foreach (var item in opening[store.Id])
                {
                    db.Inventory.Add(new InventoryBalance(store.Id, item.ProductId, CreatedAt, item.OnHand,
                        reorderThreshold: ReorderThreshold));
                }
            }
            await db.SaveChangesAsync(ct);
            Assert.Equal(requests.Length, requests.Select(cart => cart.Key).Distinct().Count());
            phase = "submit";
            var token = api.Token(staff.IdentitySubject);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = requests.Select(async request =>
            {
                await start.Task;
                return await SendCartAsync(api, request, token, diagnostics, ct);
            }).ToArray();
            start.SetResult();
            results = await Task.WhenAll(pending);

            phase = "reconcile PostgreSQL";
            balances = await db.Inventory.AsNoTracking().OrderBy(row => row.StoreId).ThenBy(row => row.ProductId).ToArrayAsync(ct);
            counts = await db.Database.SqlQueryRaw<CartCounts>("""
                SELECT (SELECT count(*) FROM retailflow.orders) AS "Orders",
                       (SELECT count(*) FROM retailflow.order_items) AS "Items",
                       (SELECT count(*) FROM retailflow.stock_reservations) AS "Reservations",
                       (SELECT count(*) FROM retailflow.inventory_movements) AS "Movements",
                       (SELECT count(*) FROM retailflow.order_events) AS "OrderEvents",
                       (SELECT count(*) FROM retailflow.outbox_events) AS "OutboxEvents",
                       (SELECT count(*) FROM retailflow.idempotency_records) AS "IdempotencyKeys",
                       (SELECT count(*) FROM retailflow.inventory
                          WHERE reserved < 0 OR on_hand < 0 OR reserved > on_hand) AS "InvalidBalances"
                """).SingleAsync(ct);
            await AssertStockInvariantsAsync(db, ct);
            var winners = results.Where(r => r.Created).Select(r => new Winner(r.Cart.StoreId, r.OrderId!.Value, r.Cart.Key,
                r.CorrelationId!.Value, r.Cart.Items.Select(i => (i.ProductId, i.Quantity)).ToArray())).ToArray();
            var lines = winners.Sum(winner => winner.Lines.Length);
            Assert.Equal(new CartCounts(winners.Length, lines, lines, lines, winners.Length, winners.Length, winners.Length, 0), counts);
            await AssertCommittedEffectsAsync(db, staff.Id, opening, winners, ct);
            reconciled = true;

            phase = "verify outcomes and lock ordering";
            Assert.Equal(requests.Length, results.Length);
            Assert.DoesNotContain(results, row => !row.Created && !row.Rejected);
            Assert.Empty(diagnostics.Signals);
            Assert.Equal(requests.Length, results.Select(row => row.CorrelationId).Distinct().Count());
            Assert.Equal(writers.Attempts, results.Sum(row => row.UpdateOrder.Length));
            foreach (var store in stores)
            {
                var local = results.Where(row => row.Cart.StoreId == store.Id).ToArray();
                Assert.Contains(local, row => row.Created);
                Assert.Contains(local, row => row.Rejected && row.UpdateOrder.Length > 1);
                var remaining = balances.Where(b => b.StoreId == store.Id).ToDictionary(b => b.ProductId, b => b.Available);
                foreach (var row in local)
                {
                    var sorted = row.Cart.Items.OrderBy(item => item.ProductId).ToArray();
                    Assert.InRange(row.UpdateOrder.Length, 1, sorted.Length);
                    Assert.Equal(sorted.Take(row.UpdateOrder.Length).Select(item => item.ProductId), row.UpdateOrder);
                    if (row.Created)
                    {
                        Assert.Equal(sorted.Length, row.UpdateOrder.Length);
                    }
                    else
                    {
                        // This workload only reserves stock, so a rejected line must still be short after settlement.
                        var rejected = sorted[row.UpdateOrder.Length - 1];
                        Assert.True(remaining[rejected.ProductId] < rejected.Quantity, row.Cart.Key);
                    }
                }
            }
            phase = "cleanup";
        }, writers, maxPoolSize: poolSize, testTimeout: TimeSpan.FromMinutes(2), configureServices: services =>
        {
            diagnostics.Configure(services);
            services.Configure<ApiRateLimits>(limits => limits.OrderCreation = requests.Length);
        }));

        var report = new
        {
            schemaVersion = 1,
            seed,
            generatedAtUtc = DateTimeOffset.UtcNow,
            poolSize,
            simultaneousWriters,
            passed = failure is null,
            failedPhase = failure is null ? null : phase,
            failureType = failure?.GetType().Name,
            opening,
            submitted = requests.Length,
            completed = results.Length,
            created = results.Count(row => row.Created),
            insufficientStock = results.Count(row => row.Rejected),
            rejectedAfterEarlierUpdates = results.Count(row => row.Rejected && row.UpdateOrder.Length > 1),
            unexpected = results.Count(row => !row.Created && !row.Rejected),
            diagnostics.Deadlocks,
            diagnostics.Retries,
            databaseTimeouts = diagnostics.Timeouts,
            clientTimeouts = results.Count(row => row.Failure == "client-timeout"),
            diagnostics.Signals,
            counts,
            reconciled,
            pendingRequests = results.Length == 0 ? requests : [],
            final = balances.Select(b => new { b.StoreId, b.ProductId, b.OnHand, b.Reserved, b.Available }),
            results
        };
        var path = await WriteConcurrencyReportAsync($"mixed-{seed}", Guid.NewGuid(), report);
        output.WriteLine("Seed {0}: created={1} insufficient={2} late_rejections={3} unexpected={4} deadlocks={5} retries={6} db_timeouts={7} client_timeouts={8}",
            seed, report.created, report.insufficientStock, report.rejectedAfterEarlierUpdates, report.unexpected,
            report.Deadlocks, report.Retries, report.databaseTimeouts, report.clientTimeouts);
        if (failure is not null)
        {
            throw new InvalidOperationException($"Seed {seed} failed during {phase}. Report: {path}", failure);
        }
    }

    private static CartRequest[] BuildCarts(int seed, Dictionary<Guid, Stock[]> opening)
    {
        var random = new Random(seed);
        var carts = new List<CartRequest>();
        foreach (var (store, products) in opening)
        {
            var a = new CartLine(products[0].ProductId, 1);
            var b = new CartLine(products[1].ProductId, 2);
            var c = new CartLine(products[2].ProductId, 1);
            var d = new CartLine(products[3].ProductId, 2);
            // A covers every possible first-line update. The final template must fail on D and undo A.
            CartLine[][] templates = [[a, b, c], [c, b, a], [b, d], [d, b], [a, c, d], [b, c],
                [d, c, b, a], [a, d with { Quantity = products[3].OnHand + 1 }]];
            for (var index = 0; index < 32; index++)
            {
                var items = templates[index % templates.Length].ToArray();
                if (index >= templates.Length)
                {
                    random.Shuffle(items);
                }
                carts.Add(new CartRequest(store, $"mixed-{seed}-{store:N}-{index:D2}", items));
            }
        }
        var requests = carts.ToArray();
        random.Shuffle(requests);
        return requests;
    }

    private static async Task<CartResult> SendCartAsync(PolicyApi api, CartRequest cart, string token,
        OrderReservationDiagnostics diagnostics, CancellationToken ct)
    {
        int? status = null;
        Guid? correlation = null;
        string? code = null;
        try
        {
            using var response = await api.SendAsync(HttpMethod.Post, OrdersRoute, token, ct,
                new { cart.StoreId, cart.Items }, cart.Key);
            status = (int)response.StatusCode;
            correlation = ReadCorrelation(response);
            if (response.StatusCode == HttpStatusCode.Created)
            {
                var body = await HttpContract.SuccessAsync(response, HttpStatusCode.Created, ct);
                Assert.Equal(cart.StoreId, body.GetProperty("storeId").GetGuid());
                Assert.Equal("reserved", body.GetProperty("status").GetString());
                Assert.Equal(cart.Items.OrderBy(i => i.ProductId), body.GetProperty("items").EnumerateArray()
                    .Select(i => new CartLine(i.GetProperty("productId").GetGuid(), i.GetProperty("quantity").GetInt32()))
                    .OrderBy(i => i.ProductId));
                return new(cart, status, null, correlation, body.GetProperty("id").GetGuid(), null, diagnostics.Updates(cart.Key));
            }

            using var error = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            code = error.RootElement.GetProperty("code").GetString();
            if (response.StatusCode == HttpStatusCode.Conflict)
            {
                await HttpContract.ProblemAsync(response, HttpStatusCode.Conflict, ct, "insufficient-stock");
            }
            return new(cart, status, code, correlation, null, null, diagnostics.Updates(cart.Key));
        }
        catch (Exception error)
        {
            var classification = error is TimeoutException or OperationCanceledException && !ct.IsCancellationRequested
                ? "client-timeout" : error.GetType().Name;
            return new(cart, status, code, correlation, null, classification, diagnostics.Updates(cart.Key));
        }
    }
}
