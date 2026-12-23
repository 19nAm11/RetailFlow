using System.Data.Common;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using RetailFlow.Domain.Orders;
using RetailFlow.Infrastructure.Persistence;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SameOrderKeyRecoversAcrossHttpDisconnectAndApiRestart(bool afterCommit) =>
        database.RunMigratedAsync(async (db, ct) =>
        {
            const string key = "interrupted-cart";
            var (storeId, subject) = await SeedOrderCreationAsync(db, ct);
            var initial = await CaptureOrderWriteStateAsync(db, ct);
            using var rsa = RSA.Create(2048);
            var signingKey = new RsaSecurityKey(rsa) { KeyId = KeyId };
            var gate = new DisconnectGate();
            IInterceptor checkpoint = afterCommit ? new PauseAfterCommit(gate) : new PauseBeforeClaimCompletion(gate);
            string token;
            string visible;
            await using (var host = new PostgreSqlApiFactory(db, Issuer, Audience, signingKey, AdminAcr,
                configureServices: services => services.ConfigureDbContext<RetailFlowDbContext>(options =>
                    options.AddInterceptors(checkpoint))))
            {
                using var client = StartLoopbackClient(host);
                var api = new PolicyApi(client, signingKey);
                token = api.Token(subject);
                using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var request = SubmitOrderAsync(api, storeId, token, connection.Token, key);
                try
                {
                    var first = await Task.WhenAny(gate.Reached.Task, request).WaitAsync(TimeSpan.FromSeconds(15), ct);
                    if (first == request)
                    {
                        using var premature = await request;
                        Assert.Fail($"HTTP {(int)premature.StatusCode} before the disconnect checkpoint.");
                    }

                    // A separate connection can only see committed changes, even while the first host is paused.
                    visible = await CaptureOrderWriteStateAsync(db, ct);
                    if (afterCommit)
                    {
                        await AssertSingleCommittedCartAsync(db, ct);
                    }
                    else
                    {
                        Assert.Equal(initial, visible);
                    }
                }
                finally
                {
                    await connection.CancelAsync();
                }

                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                {
                    using var unexpected = await request;
                });
                await gate.Disconnected.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }

            Assert.Equal(visible, await CaptureOrderWriteStateAsync(db, ct));
            await using var restarted = new PostgreSqlApiFactory(db, Issuer, Audience, signingKey, AdminAcr);
            using var retryClient = StartLoopbackClient(restarted);
            var retryApi = new PolicyApi(retryClient, signingKey);
            using var retry = await SubmitOrderAsync(retryApi, storeId, token, ct, key);
            var recovered = await AssertSubmissionAsync(retry, storeId, replay: afterCommit, ct);
            if (afterCommit)
            {
                Assert.Equal(visible, await CaptureOrderWriteStateAsync(db, ct));
            }

            var orderId = recovered.GetProperty("id").GetGuid();
            await AssertOnlyOrderBindingAsync(db, storeId, orderId, key, ct);
            var saved = await db.Orders.AsNoTracking().SingleAsync(ct);
            Assert.Equal(saved.ExpiresAtUtc, recovered.GetProperty("expiresAt").GetDateTime());
            var committed = await CaptureOrderWriteStateAsync(db, ct);
            using var repeat = await SubmitOrderAsync(retryApi, storeId, token, ct, key, reverse: true);
            Assert.True(JsonElement.DeepEquals(recovered, await AssertSubmissionAsync(repeat, storeId, replay: true, ct)));
            Assert.NotEqual(ReadCorrelation(retry), ReadCorrelation(repeat));
            Assert.Equal(committed, await CaptureOrderWriteStateAsync(db, ct));
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task LostTerminalResponseReplaysWithoutAnotherBusinessEffect(bool confirm) =>
        database.RunMigratedAsync(async (db, ct) =>
        {
            using var rsa = RSA.Create(2048);
            var signingKey = new RsaSecurityKey(rsa) { KeyId = KeyId };
            await using var healthy = new PostgreSqlApiFactory(db, Issuer, Audience, signingKey, AdminAcr);
            using var client = StartLoopbackClient(healthy);
            var api = new PolicyApi(client, signingKey);
            var (id, _, token) = await SeedReservedOrderAsync(db, api, ct);
            var route = confirm ? ConfirmRoute(id) : CancelRoute(id);
            var opposite = confirm ? CancelRoute(id) : ConfirmRoute(id);
            var expected = confirm ? OrderStatus.Confirmed : OrderStatus.Cancelled;
            var gate = new DisconnectGate();
            string committed;
            await using (var interrupted = new PostgreSqlApiFactory(db, Issuer, Audience, signingKey, AdminAcr,
                configureServices: services => services.ConfigureDbContext<RetailFlowDbContext>(options =>
                    options.AddInterceptors(new PauseAfterCommit(gate)))))
            {
                using var paused = StartLoopbackClient(interrupted);
                using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var request = new PolicyApi(paused, signingKey).SendAsync(HttpMethod.Post, route, token, connection.Token);
                try
                {
                    await gate.Reached.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
                    committed = await CaptureOrderWriteStateAsync(db, ct);
                    Assert.Equal(expected, (await db.Orders.AsNoTracking().SingleAsync(ct)).Status);
                    var stock = await ReadOrderInventoryAsync(db, ct);
                    Assert.Equal(confirm ? new[] { 8, 7 } : new[] { 10, 10 }, stock.Select(row => row.OnHand));
                    Assert.All(stock, row => Assert.Equal(0, row.Reserved));
                    Assert.Equal(2, await db.OrderEvents.CountAsync(ct));
                    Assert.Equal(2, await db.OutboxEvents.CountAsync(ct));
                    Assert.Equal(4, await db.InventoryMovements.CountAsync(ct));
                }
                finally
                {
                    await connection.CancelAsync();
                }
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { using var response = await request; });
                await gate.Disconnected.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }

            using var replay = await api.SendAsync(HttpMethod.Post, route, token, ct);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            using var body = JsonDocument.Parse(await replay.Content.ReadAsStringAsync(ct));
            Assert.Equal(id, body.RootElement.GetProperty("id").GetGuid());
            Assert.Equal(confirm ? "confirmed" : "cancelled", body.RootElement.GetProperty("status").GetString());
            using var conflict = await api.SendAsync(HttpMethod.Post, opposite, token, ct);
            await AssertOrderProblemAsync(conflict, HttpStatusCode.Conflict, "order-state-conflict", ct);
            Assert.Equal(committed, await CaptureOrderWriteStateAsync(db, ct));
        });

    private static HttpClient StartLoopbackClient(PostgreSqlApiFactory host)
    {
        host.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        host.StartServer();
        var server = host.Services.GetRequiredService<IServer>();
        var address = new Uri(Assert.Single(server.Features.Get<IServerAddressesFeature>()!.Addresses));
        Assert.True(address.IsLoopback);
        return new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { BaseAddress = address };
    }

    // The interceptors only pause work. The loopback client must actually disconnect to release them.
    private sealed class DisconnectGate
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Disconnected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task WaitAsync(CancellationToken requestAborted)
        {
            using var registration = requestAborted.Register(() => Disconnected.TrySetResult());
            Reached.SetResult();
            await Disconnected.Task.WaitAsync(TimeSpan.FromSeconds(20));
        }
    }

    private sealed class PauseBeforeClaimCompletion(DisconnectGate gate) : DbCommandInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("UPDATE retailflow.idempotency_records", StringComparison.Ordinal))
            {
                // Verify this is an actual incomplete claim with the business writes already staged.
                await using var check = command.Connection!.CreateCommand();
                check.Transaction = command.Transaction;
                check.CommandText = """
                    SELECT (SELECT count(*) FROM retailflow.idempotency_records WHERE status = 'processing') = 1
                       AND (SELECT count(*) FROM retailflow.orders) = 1
                       AND (SELECT count(*) FROM retailflow.stock_reservations) = 2
                       AND (SELECT sum(reserved) FROM retailflow.inventory) = 5
                       AND (SELECT count(*) FROM retailflow.inventory_movements) = 2
                       AND (SELECT count(*) FROM retailflow.outbox_events) = 1
                    """;
                Assert.True(Assert.IsType<bool>(await check.ExecuteScalarAsync(cancellationToken)));
                await gate.WaitAsync(cancellationToken);
            }
            return result;
        }
    }

    private sealed class PauseAfterCommit(DisconnectGate gate) : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default) => gate.WaitAsync(cancellationToken);
    }
}
