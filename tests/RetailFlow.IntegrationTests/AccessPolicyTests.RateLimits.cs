using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using RetailFlow.Api.Http;
using RetailFlow.Application.Access;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Fact]
    public Task ConcurrentOrderRateLimitAdmitsOnlyTheConfiguredBudget() => RunAsync(async (db, api, ct) =>
    {
        var (store, subject) = await SeedOrderCreationAsync(db, ct, onHand: 100);
        var token = api.Token(subject);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = Enumerable.Range(0, 16).Select(async index =>
        {
            await start.Task;
            using var response = await SubmitOrderAsync(api, store, token, ct, $"burst-{index}");
            if (response.StatusCode == HttpStatusCode.Created)
            {
                return true;
            }
            await HttpContract.RateLimitedAsync(response, ct);
            return false;
        }).ToArray();
        start.SetResult();
        Assert.Equal(3, (await Task.WhenAll(attempts)).Count(accepted => accepted));
        Assert.Equal(3, await db.Orders.CountAsync(ct));
        Assert.Equal(3, await db.IdempotencyRecords.CountAsync(ct));
        Assert.Equal(3, await db.OutboxEvents.CountAsync(ct));
        Assert.Equal(6, await db.InventoryMovements.CountAsync(ct));
        Assert.Equal(new[] { 6, 9 }, (await ReadOrderInventoryAsync(db, ct)).Select(row => row.Reserved));
    }, configureServices: services => services.Configure<ApiRateLimits>(limits => limits.OrderCreation = 3));

    [Fact]
    public Task OrderRateLimitIsLocalButIdempotencyAndInventoryAreShared() =>
        database.RunMigratedAsync(async (db, ct) =>
        {
            var (store, subject) = await SeedOrderCreationAsync(db, ct);
            var colleague = User("other-associate");
            db.AddRange(colleague, Membership(colleague, await db.Stores.SingleAsync(ct), StoreRoles.Associate));
            await db.SaveChangesAsync(ct);
            using var rsa = RSA.Create(2048);
            var key = new RsaSecurityKey(rsa) { KeyId = KeyId };
            PostgreSqlApiFactory Replica() => new(db, Issuer, Audience, key, AdminAcr,
                configureServices: services => services.Configure<ApiRateLimits>(options => options.OrderCreation = 1));

            await using var first = Replica();
            await using var second = Replica();
            using var clientA = first.CreateClient();
            using var clientB = second.CreateClient();
            var api = new PolicyApi(clientA, key);
            var token = api.Token(subject);
            using var created = await SubmitOrderAsync(api, store, token, ct, "one");
            var order = await HttpContract.SuccessAsync(created, HttpStatusCode.Created, ct);
            var before = await CaptureOrderWriteStateAsync(db, ct);

            // Changing the JWT, route spelling, key or payload cannot reset a subject's budget.
            using var blocked = await api.SendAsync(HttpMethod.Post, "/API/v1/orders/", api.Token(subject, mfa: true), ct,
                new { storeId = store, items = new[] { new { productId = OrderFirstProduct, quantity = 1 } } }, "two");
            await HttpContract.RateLimitedAsync(blocked, ct);
            Assert.False(blocked.Headers.Contains("Idempotency-Replayed"));
            using var blockedReplay = await SubmitOrderAsync(api, store, token, ct, "one");
            await HttpContract.RateLimitedAsync(blockedReplay, ct);
            Assert.Equal(before, await CaptureOrderWriteStateAsync(db, ct));

            using var replay = await SubmitOrderAsync(new PolicyApi(clientB, key), store, token, ct, "one");
            var same = await HttpContract.SuccessAsync(replay, HttpStatusCode.OK, ct);
            Assert.Equal(order.GetProperty("id").GetGuid(), same.GetProperty("id").GetGuid());
            Assert.Equal("true", Assert.Single(replay.Headers.GetValues("Idempotency-Replayed")));
            await AssertSingleCommittedCartAsync(db, ct);

            using var cancel = await api.SendAsync(HttpMethod.Post, CancelRoute(order.GetProperty("id").GetGuid()), token, ct);
            await HttpContract.SuccessAsync(cancel, HttpStatusCode.OK, ct);
            using var independent = await SubmitOrderAsync(api, store, api.Token(colleague.IdentitySubject), ct, "two");
            await HttpContract.SuccessAsync(independent, HttpStatusCode.Created, ct);
        });

    [Fact]
    public Task RateLimitsSeparateInvalidCredentialsProfileReadsAndWrites() => RunAsync(async (db, api, ct) =>
    {
        var (_, subject) = await SeedOrderCreationAsync(db, ct);
        var token = api.Token(subject);
        const string profile = "/api/v1/users/me";
        using var invalid = await api.SendAsync(HttpMethod.Get, profile, api.Token(subject, audience: "wrong"), ct);
        await HttpContract.ProblemAsync(invalid, HttpStatusCode.Unauthorized, ct);
        using var anonymous = await api.SendAsync(HttpMethod.Get, OrdersRoute, null, ct);
        await HttpContract.RateLimitedAsync(anonymous, ct);
        using var account = await api.SendAsync(HttpMethod.Get, profile, token, ct);
        await HttpContract.SuccessAsync(account, HttpStatusCode.OK, ct);
        using var blockedProfile = await api.SendAsync(HttpMethod.Get, profile, token, ct);
        await HttpContract.RateLimitedAsync(blockedProfile, ct);
        using var stores = await api.SendAsync(HttpMethod.Get, "/api/v1/stores?limit=100", token, ct);
        await HttpContract.SuccessAsync(stores, HttpStatusCode.OK, ct);
        using var blockedRead = await api.SendAsync(HttpMethod.Get, "/api/v1/stores?limit=1", token, ct);
        await HttpContract.RateLimitedAsync(blockedRead, ct);
        using var denied = await api.SendAsync(HttpMethod.Post, "/api/v1/products", token, ct);
        await HttpContract.ProblemAsync(denied, HttpStatusCode.Forbidden, ct);
        using var blockedWrite = await api.SendAsync(HttpMethod.Post, "/api/v1/stores", token, ct);
        await HttpContract.RateLimitedAsync(blockedWrite, ct);
    }, configureServices: services => services.Configure<ApiRateLimits>(limits =>
        limits.Anonymous = limits.Profile = limits.Reads = limits.Writes = 1));

    [Fact]
    public Task ChunkedOrderAboveBodyLimitNeverCreatesAReservation() => database.RunMigratedAsync(async (db, ct) =>
    {
        var (store, subject) = await SeedOrderCreationAsync(db, ct);
        var before = await CaptureOrderWriteStateAsync(db, ct);
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = KeyId };
        await using var host = new PostgreSqlApiFactory(db, Issuer, Audience, key, AdminAcr);
        using var client = StartLoopbackClient(host);
        var json = $$"""{"storeId":"{{store}}","items":[{"productId":"{{OrderFirstProduct}}","quantity":1}]}""";
        using var request = new HttpRequestMessage(HttpMethod.Post, OrdersRoute)
        {
            Content = new StringContent(json.PadLeft(65537), Encoding.UTF8, "application/json")
        };
        request.Headers.TransferEncodingChunked = true;
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", new PolicyApi(client, key).Token(subject));
        request.Headers.Add("Idempotency-Key", "oversized-stream");
        using var response = await client.SendAsync(request, ct);
        await HttpContract.ProblemAsync(response, HttpStatusCode.RequestEntityTooLarge, ct, "request-too-large");
        Assert.Equal(before, await CaptureOrderWriteStateAsync(db, ct));
    });
}
