using System.Net;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using RetailFlow.Infrastructure.Persistence;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Theory]
    [Trait("Category", "FaultInjection")]
    [InlineData(false)]
    [InlineData(true)]
    public Task DatabaseDisconnectFailsClosedAndRecoversWithoutAnApiRestart(bool duringCreate)
    {
        database.RequireOwnedContainer();
        return database.RunMigratedAsync(async (db, ct) =>
        {
            const string key = "disconnect-database";
            var (store, subject) = await SeedOrderCreationAsync(db, ct);
            var baseline = await CaptureOrderWriteStateAsync(db, ct);
            await using var relay = new PostgresFaultRelay(database, db.Database.GetConnectionString()!);
            var options = new DbContextOptionsBuilder<RetailFlowDbContext>();
            options.UseRetailFlowPostgres(relay.ConnectionString);
            await using var routed = new RetailFlowDbContext(options.Options);
            using var rsa = RSA.Create(2048);
            var signingKey = new RsaSecurityKey(rsa) { KeyId = KeyId };
            var gate = new OrderCommitGate();
            await using var host = new PostgreSqlApiFactory(routed, Issuer, Audience, signingKey, AdminAcr,
                configureServices: services => services.ConfigureDbContext<RetailFlowDbContext>(o => o.AddInterceptors(gate)),
                allowLoopbackReadiness: true);
            using var client = StartLoopbackClient(host);
            var api = new PolicyApi(client, signingKey);
            var token = api.Token(subject);
            await AssertHealthAsync(HttpStatusCode.OK);

            Task<HttpResponseMessage> pending;
            if (duringCreate)
            {
                var pause = gate.PauseNextCommit();
                pending = SubmitOrderAsync(api, store, token, ct, key);
                try
                {
                    await pause.Waiting.WaitAsync(TimeSpan.FromSeconds(15), ct);
                    Assert.Equal(baseline, await CaptureOrderWriteStateAsync(db, ct));
                    relay.Disconnect();
                }
                finally
                {
                    pause.Open();
                }
            }
            else
            {
                // Hold only the test inventory table so the connection is cut inside the authorized SELECT.
                await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
                await connection.OpenAsync(ct);
                await using var blocker = await connection.BeginTransactionAsync(ct);
                await using var command = new NpgsqlCommand("LOCK TABLE retailflow.inventory IN ACCESS EXCLUSIVE MODE", connection, blocker);
                await command.ExecuteNonQueryAsync(ct);
                pending = api.SendAsync(HttpMethod.Get, InventoryListPath(store), token, ct);
                await PostgreSqlTestDatabase.WaitForBlockedStatementsAsync(db, "FROM retailflow.inventory", ct);
                relay.Disconnect();
                await blocker.RollbackAsync(ct);
            }

            using var failure = await pending.WaitAsync(TimeSpan.FromSeconds(25), ct);
            await AssertContractProblemAsync(failure, HttpStatusCode.InternalServerError, ct, "internal-error");
            await AssertHealthAsync(HttpStatusCode.ServiceUnavailable);
            Assert.Equal(baseline, await CaptureOrderWriteStateAsync(db, ct));

            relay.Restore();
            await AssertHealthAsync(HttpStatusCode.OK);
            var inventory = await ReadInventoryPageAsync(api, InventoryListPath(store), token, ct);
            Assert.Equal(2, inventory.Items.Length);
            Assert.All(inventory.Items, row => Assert.Equal(10, row.GetProperty("available").GetInt32()));
            using var retry = await SubmitOrderAsync(api, store, token, ct, key);
            var order = await AssertSubmissionAsync(retry, store, replay: false, ct);
            using var replay = await SubmitOrderAsync(api, store, token, ct, key);
            var id = order.GetProperty("id").GetGuid();
            Assert.Equal(id, (await AssertSubmissionAsync(replay, store, replay: true, ct)).GetProperty("id").GetGuid());
            await AssertOnlyOrderBindingAsync(db, store, id, key, ct);
            output.WriteLine($"duringCreate={duringCreate} interrupted={(int)failure.StatusCode} retry={(int)retry.StatusCode} replay={(int)replay.StatusCode}");

            async Task AssertHealthAsync(HttpStatusCode expected)
            {
                using var live = await client.GetAsync("/health/live", ct);
                using var ready = await client.GetAsync("/health/ready", ct);
                Assert.Equal(HttpStatusCode.OK, live.StatusCode);
                Assert.Equal(expected, ready.StatusCode);
                output.WriteLine($"live={(int)live.StatusCode} ready={(int)ready.StatusCode}");
            }
        });
    }
}
