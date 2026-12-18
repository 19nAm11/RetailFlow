using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Fact]
    public Task CreateOrderValidatesTheLiveRequestAndLeavesNoWrites() => RunAsync(async (db, api, ct) =>
    {
        var (storeId, subject) = await SeedOrderCreationAsync(db, ct);
        var token = api.Token(subject);
        var baseline = await CaptureOrderWriteStateAsync(db, ct);
        var line = $$"""{"productId":"{{OrderFirstProduct:D}}","quantity":1}""";
        string Body(string items) => $$"""{"storeId":"{{storeId:D}}","items":{{items}}}""";
        var valid = Body($"[{line}]");

        foreach (var body in new[]
        {
            valid[..^1], "null", """{"items":[]}""", $$"""{"storeId":"{{storeId:D}}"}""", Body("null"), Body("{}"),
            Body($"[{line.Replace("\"quantity\":1", "\"quantity\":\"1\"", StringComparison.Ordinal)}]"),
            Body($"[{line.Replace("\"quantity\":1", "\"quantity\":1.5", StringComparison.Ordinal)}]"),
            Body($"[{line.Replace("\"quantity\":1", "\"quantity\":2147483648", StringComparison.Ordinal)}]"),
            Body($"[{line[..^1]},\"quantity\":2}}]"), Body($"[{line[..^1]},\"unitPrice\":0}}]"),
            valid[..^1] + ""","status":"confirmed"}"""
        })
        {
            await RejectAsync(body);
        }

        foreach (var (body, field) in new[]
        {
            (Body("[]"), "items"),
            (Body(JsonSerializer.Serialize(Enumerable.Range(0, 51).Select(_ => new { productId = Guid.NewGuid(), quantity = 1 }))), "items"),
            (Body("[null]"), "items[0]"),
            (Body($"[{line},{line}]"), "items[1].productId"),
            (Body($"[{line.Replace(OrderFirstProduct.ToString("D"), Guid.Empty.ToString("D"), StringComparison.Ordinal)}]"), "items[0].productId"),
            (valid.Replace(storeId.ToString("D"), Guid.Empty.ToString("D"), StringComparison.Ordinal), "storeId"),
            (Body($"[{line.Replace("\"quantity\":1", "\"quantity\":0", StringComparison.Ordinal)}]"), "items[0].quantity"),
            (Body($"[{line.Replace("\"quantity\":1", "\"quantity\":-1", StringComparison.Ordinal)}]"), "items[0].quantity")
        })
        {
            await RejectAsync(body, field: field);
        }

        foreach (var key in new[] { null, "cart 123", "a,b", new string('X', 129) })
        {
            await RejectAsync(valid, key: key, code: "invalid-idempotency-key", field: "idempotencyKey");
        }

        await RejectAsync(valid, contentType: "text/plain", status: HttpStatusCode.UnsupportedMediaType, code: "unsupported-media-type");
        await RejectAsync(valid.PadRight(65537), status: HttpStatusCode.RequestEntityTooLarge, code: "request-too-large");
        Assert.Equal(baseline, await CaptureOrderWriteStateAsync(db, ct));

        async Task RejectAsync(string body, string? field = null, string? key = "live-validation",
            HttpStatusCode status = HttpStatusCode.BadRequest, string code = "validation-failed", string contentType = "application/json")
        {
            using var response = await api.SendAsync(HttpMethod.Post, OrdersRoute, token, ct,
                new StringContent(body, Encoding.UTF8, contentType), idempotencyKey: key);
            await AssertOrderProblemAsync(response, status, code, ct);
            if (field is not null)
            {
                using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                Assert.False(string.IsNullOrWhiteSpace(problem.RootElement.GetProperty("errors").GetProperty(field)[0].GetString()));
            }
        }
    });

    [Fact]
    public Task CreateOrderAcceptsTheMaximumCartAndKeyAtTheLiveEndpoint() => RunAsync(async (db, api, ct) =>
    {
        var (storeId, subject) = await SeedOrderCreationAsync(db, ct);
        var extra = Enumerable.Range(1, 48).Select(index =>
            new Product(Guid.NewGuid(), $"MAX-{index:D2}", $"Product {index}", null, 1m, CreatedAt)).ToArray();
        db.Products.AddRange(extra);
        db.Inventory.AddRange(extra.Select(product => new InventoryBalance(storeId, product.Id, CreatedAt, onHand: 1)));
        await db.SaveChangesAsync(ct);
        var ids = extra.Select(product => product.Id).Concat([OrderFirstProduct, OrderLastProduct]).Order().ToArray();
        var token = api.Token(subject);
        var key = new string('k', 128);
        using var created = await api.SendAsync(HttpMethod.Post, OrdersRoute, token, ct,
            new { storeId, items = ids.Select(productId => new { productId, quantity = 1 }) }, idempotencyKey: key);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("application/json", created.Content.Headers.ContentType?.MediaType);
        using var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync(ct));
        var orderId = body.RootElement.GetProperty("id").GetGuid();
        Assert.Equal(55m, body.RootElement.GetProperty("totalAmount").GetDecimal());
        Assert.Equal(ids, body.RootElement.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("productId").GetGuid()).Order());
        Assert.All(body.RootElement.GetProperty("items").EnumerateArray(), item => Assert.Equal(1, item.GetProperty("quantity").GetInt32()));
        Assert.Equal($"/api/v1/stores/{storeId:D}/orders/{orderId:D}", created.Headers.Location?.OriginalString);
        Assert.Equal(50, await db.StockReservations.CountAsync(row => row.OrderId == orderId, ct));
        Assert.Equal(50, await db.InventoryMovements.CountAsync(row => row.OrderId == orderId, ct));
        Assert.Equal(50, await db.Inventory.SumAsync(row => row.Reserved, ct));
        Assert.Equal(1, await db.OutboxEvents.CountAsync(ct));
        Assert.Equal(1, await db.OrderEvents.CountAsync(ct));
        Assert.Equal(key, await db.IdempotencyRecords.Select(row => row.IdempotencyKey).SingleAsync(ct));
    });

    [Fact]
    public Task CreateOrderRollsBackReservedLinesWhenTheServerCalculatedTotalOverflows() => RunAsync(async (db, api, ct) =>
    {
        const int units = 1_000_001;
        var (storeId, subject) = await SeedOrderCreationAsync(db, ct, onHand: units);
        var product = await db.Products.SingleAsync(row => row.Id == OrderLastProduct, ct);
        product.SetUnitPrice(Product.MaxUnitPrice, CreatedAt.AddMinutes(1));
        await db.SaveChangesAsync(ct);
        var token = api.Token(subject);
        var baseline = await CaptureOrderWriteStateAsync(db, ct);
        using var rejected = await SubmitOrderAsync(api, storeId, token, ct, key: "oversized-total", lastQuantity: units);
        await AssertOrderProblemAsync(rejected, HttpStatusCode.BadRequest, "validation-failed", ct);
        using var problem = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync(ct));
        Assert.Contains("total", problem.RootElement.GetProperty("errors").GetProperty("items")[0].GetString()!);
        Assert.Equal(baseline, await CaptureOrderWriteStateAsync(db, ct));

        using var recovered = await SubmitOrderAsync(api, storeId, token, ct, key: "oversized-total");
        Assert.Equal(HttpStatusCode.Created, recovered.StatusCode);
        await AssertSingleCommittedCartAsync(db, ct);
    });

    [Fact]
    public Task OrderEndpointsRejectInvalidAuthenticationWithoutChangingState() => RunAsync(async (db, api, ct) =>
    {
        var (orderId, storeId, _) = await SeedReservedOrderAsync(db, api, ct);
        var disabled = User("disabled-order-account", isAdmin: true, disabled: true);
        db.UserAccounts.Add(disabled);
        await db.SaveChangesAsync(ct);
        var from = CreatedAt;
        var to = from.AddDays(1);
        var route = $"{OrdersRoute}/{orderId:D}";
        var paths = new (HttpMethod Method, string Path, object? Body)[]
        {
            (HttpMethod.Get, OrdersRoute, null),
            (HttpMethod.Get, route, null),
            (HttpMethod.Get, $"{StoreCollection}/{storeId:D}/orders/{orderId:D}", null),
            (HttpMethod.Get, $"{route}/events", null),
            (HttpMethod.Post, OrdersRoute, new { storeId, items = new[] { new { productId = OrderFirstProduct, quantity = 1 } } }),
            (HttpMethod.Post, ConfirmRoute(orderId), null),
            (HttpMethod.Post, CancelRoute(orderId), null),
            (HttpMethod.Post, SummaryRoute, new { storeIds = new[] { storeId }, from, to })
        };
        var baseline = await CaptureOrderWriteStateAsync(db, ct);
        foreach (var (token, status) in new[]
        {
            ((string?)null, HttpStatusCode.Unauthorized),
            ("invalid-token", HttpStatusCode.Unauthorized),
            (api.Token("unknown-order-account"), HttpStatusCode.Forbidden),
            (api.Token(disabled.IdentitySubject, mfa: true), HttpStatusCode.Forbidden)
        })
        {
            foreach (var (method, path, body) in paths)
            {
                using var response = await api.SendAsync(method, path, token, ct, body, idempotencyKey: "denied-command");
                await AssertContractProblemAsync(response, status, ct);
            }
        }

        Assert.Equal(baseline, await CaptureOrderWriteStateAsync(db, ct));
    });

    [Fact]
    public Task TerminalOrderCommandsRejectInvalidRoutesBodiesAndInactiveStores() => RunAsync(async (db, api, ct) =>
    {
        var (orderId, storeId, token) = await SeedReservedOrderAsync(db, api, ct);
        var admin = User("order-closure-admin", isAdmin: true);
        var store = await db.Stores.SingleAsync(row => row.Id == storeId, ct);
        db.UserAccounts.Add(admin);
        await db.SaveChangesAsync(ct);
        var baseline = await CaptureOrderWriteStateAsync(db, ct);
        var missing = Guid.NewGuid();
        foreach (var action in new[] { "confirm", "cancel" })
        {
            foreach (var id in new[] { "invalid", Guid.Empty.ToString("D"), missing.ToString("D") })
            {
                using var absent = await api.SendAsync(HttpMethod.Post, $"{OrdersRoute}/{id}/{action}", token, ct);
                await AssertOrderProblemAsync(absent, HttpStatusCode.NotFound, "not-found", ct);
            }

            using var body = await api.SendAsync(HttpMethod.Post, $"{OrdersRoute}/{orderId:D}/{action}", token, ct, new { status = "confirmed" });
            await AssertOrderProblemAsync(body, HttpStatusCode.BadRequest, "validation-failed", ct);
        }

        store.SetActive(false, CreatedAt.AddMinutes(1));
        await db.SaveChangesAsync(ct);
        foreach (var path in new[] { ConfirmRoute(orderId), CancelRoute(orderId) })
        {
            using var hidden = await api.SendAsync(HttpMethod.Post, path, token, ct);
            await AssertOrderProblemAsync(hidden, HttpStatusCode.NotFound, "not-found", ct);
            using var forbidden = await api.SendAsync(HttpMethod.Post, path, api.Token(admin.IdentitySubject, mfa: true), ct);
            await AssertOrderProblemAsync(forbidden, HttpStatusCode.Forbidden, "forbidden", ct);
        }

        Assert.Equal(baseline, await CaptureOrderWriteStateAsync(db, ct));
    });
}
