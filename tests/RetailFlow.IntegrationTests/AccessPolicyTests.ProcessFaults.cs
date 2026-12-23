using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using RabbitMQ.Client;
using RetailFlow.Domain.Orders;
using RetailFlow.Infrastructure.Messaging;
using RetailFlow.Worker;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Theory]
    [Trait("Category", "FaultInjection")]
    [InlineData(false)]
    [InlineData(true)]
    public Task ApiProcessExitRecoversWithOriginalKey(bool afterCommit)
    {
        database.RequireOwnedContainer();
        return database.RunMigratedAsync(async (db, ct) =>
        {
            const string key = "crash-order";
            var (store, subject) = await SeedOrderCreationAsync(db, ct);
            var baseline = await CaptureOrderWriteStateAsync(db, ct);
            using var rsa = RSA.Create(2048);
            var signingKey = new RsaSecurityKey(rsa) { KeyId = KeyId };
            var settings = new FaultSettings(db.Database.GetConnectionString()!,
                Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo()), afterCommit);
            await using var child = new FaultChild(settings);
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
            {
                BaseAddress = await child.Address.WaitAsync(TimeSpan.FromSeconds(20), ct)
            };
            var api = new PolicyApi(client, signingKey);
            var token = api.Token(subject);
            var pending = SubmitOrderAsync(api, store, token, ct, key);
            Assert.Same(child.Checkpoint, await Task.WhenAny(pending, child.Checkpoint).WaitAsync(TimeSpan.FromSeconds(15), ct));
            await child.Checkpoint;
            var visible = await CaptureOrderWriteStateAsync(db, ct);
            if (afterCommit)
            {
                await AssertSingleCommittedCartAsync(db, ct);
            }
            else
            {
                Assert.Equal(baseline, visible);
            }

            await child.TerminateAsync();
            await Assert.ThrowsAnyAsync<HttpRequestException>(async () => { using var unexpected = await pending; });
            Assert.Equal(visible, await CaptureOrderWriteStateAsync(db, ct));
            await using var restarted = new PostgreSqlApiFactory(db, Issuer, Audience, signingKey, AdminAcr);
            using var retryClient = StartLoopbackClient(restarted);
            var retryApi = new PolicyApi(retryClient, signingKey);
            using var retry = await SubmitOrderAsync(retryApi, store, token, ct, key);
            var order = await AssertSubmissionAsync(retry, store, replay: afterCommit, ct);
            var id = order.GetProperty("id").GetGuid();
            await AssertOnlyOrderBindingAsync(db, store, id, key, ct);
            var committed = await CaptureOrderWriteStateAsync(db, ct);
            if (afterCommit)
            {
                Assert.Equal(visible, committed);
            }
            using var replay = await SubmitOrderAsync(retryApi, store, token, ct, key);
            Assert.Equal(id, (await AssertSubmissionAsync(replay, store, replay: true, ct)).GetProperty("id").GetGuid());
            Assert.Equal(committed, await CaptureOrderWriteStateAsync(db, ct));
            output.WriteLine($"afterCommit={afterCommit} retry={(int)retry.StatusCode} replay={(int)replay.StatusCode} order={id}");
        });
    }

    [Fact]
    [Trait("Category", "FaultInjection")]
    [Trait("Category", "RabbitMQ")]
    public async Task DispatcherProcessExitAfterConfirmationRecoversAtRealLeaseExpiry()
    {
        database.RequireOwnedContainer();
        await using var broker = new RabbitMqTestBroker();
        await broker.StartAsync();
        var factory = new ConnectionFactory { Uri = broker.ConnectionUri, AutomaticRecoveryEnabled = false };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var probe = await factory.CreateConnectionAsync(timeout.Token);
        await using var channel = await probe.CreateChannelAsync(cancellationToken: timeout.Token);
        await RunAsync(async (db, api, ct) =>
        {
            const string key = "crash-dispatch";
            var (store, subject) = await SeedOrderCreationAsync(db, ct);
            using var response = await SubmitOrderAsync(api, store, api.Token(subject), ct, key);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var id = await ReadOrderIdAsync(response, ct);
            await RabbitMqTopology.DeclareAsync(channel, ct);
            await using var child = new FaultChild(new FaultSettings(db.Database.GetConnectionString()!, Broker: broker.ConnectionUri));
            await child.Checkpoint.WaitAsync(TimeSpan.FromSeconds(25), ct);
            await child.TerminateAsync();

            var abandoned = await db.OutboxEvents.AsNoTracking().SingleAsync(ct);
            Assert.Equal(1, abandoned.AttemptCount);
            Assert.NotNull(abandoned.ClaimToken);
            Assert.Null(abandoned.PublishedAtUtc);
            Assert.Equal(1u, (await channel.QueueDeclarePassiveAsync(RabbitMqTopology.AuditQueue, ct)).MessageCount);
            Assert.Equal(1u, (await channel.QueueDeclarePassiveAsync(RabbitMqTopology.OrderAnalyticsQueue, ct)).MessageCount);
            Assert.Empty(await db.ProcessedMessages.ToListAsync(ct));

            var timer = Stopwatch.StartNew();
            using var replacement = CreateBrokerOutageWorker(db, broker.ConnectionUri);
            await replacement.StartAsync(ct);
            try
            {
                var receipts = await WaitForBrokerOutagePhaseAsync("first delivery to both subscribers",
                    token => db.ProcessedMessages.AsNoTracking().OrderBy(row => row.ConsumerName)
                        .Select(row => new { row.ConsumerName, row.EventId, row.ProcessedAtUtc }).ToArrayAsync(token),
                    rows => rows.Length == 2, ct);
                Assert.Equal(new[] { OrderAnalyticsEventHandler.ConsumerName, ProcessedAuditEventHandler.ConsumerName },
                    receipts.Select(row => row.ConsumerName));
                Assert.All(receipts, row => Assert.Equal(abandoned.EventId, row.EventId));
                Assert.All(receipts, row => Assert.True(row.ProcessedAtUtc < abandoned.DispatchAfterAtUtc));

                // Do not shorten the lease. Wait for a normal replacement dispatcher to reclaim and mark it.
                var published = await WaitForBrokerOutagePhaseAsync("real outbox lease and republication",
                    token => db.OutboxEvents.AsNoTracking().SingleAsync(token), row => row.PublishedAtUtc.HasValue,
                    ct, TimeSpan.FromSeconds(90));
                Assert.Equal((abandoned.EventId, 2), (published.EventId, published.AttemptCount));
                Assert.True(published.PublishedAtUtc >= abandoned.DispatchAfterAtUtc);
                Assert.Null(published.QuarantinedAtUtc);
                Assert.Null(published.ClaimToken);
                output.WriteLine($"event={published.EventId} attempts={published.AttemptCount} recoveryMs={timer.ElapsedMilliseconds}");

                // Prefetch one makes the next event a settlement barrier for both copies of the reservation.
                using var confirm = await api.SendAsync(HttpMethod.Post, ConfirmRoute(id), api.Token(subject), ct);
                Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
                await WaitForBrokerOutagePhaseAsync("both confirmation receipts",
                    token => db.ProcessedMessages.CountAsync(token), count => count == 4, ct);
                Assert.Equal(receipts, await db.ProcessedMessages.AsNoTracking().Where(row => row.EventId == abandoned.EventId)
                    .OrderBy(row => row.ConsumerName).Select(row => new { row.ConsumerName, row.EventId, row.ProcessedAtUtc }).ToArrayAsync(ct));
                var sale = await db.OrderAnalytics.AsNoTracking().SingleAsync(ct);
                Assert.Equal((id, OrderStatus.Confirmed, 18.75m), (sale.OrderId, sale.Status, sale.CompletedSalesAmount));
                Assert.Equal(1, await db.Orders.CountAsync(ct));
                Assert.Equal(4, await db.InventoryMovements.CountAsync(ct));
                await AssertStockInvariantsAsync(db, ct);
                Assert.Equal(0u, (await channel.QueueDeclarePassiveAsync(RabbitMqTopology.AuditDeadLetterQueue, ct)).MessageCount);
                Assert.Equal(0u, (await channel.QueueDeclarePassiveAsync(RabbitMqTopology.OrderAnalyticsDeadLetterQueue, ct)).MessageCount);
            }
            finally
            {
                await replacement.StopAsync(CancellationToken.None);
            }
        }, testTimeout: TimeSpan.FromMinutes(3));
    }
}
