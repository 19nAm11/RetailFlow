using Microsoft.Extensions.Diagnostics.HealthChecks;
using System.Net;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using RetailFlow.Infrastructure.Persistence;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Fact]
    public Task ExistingSchemaCanTransferToMigrationOwnerWithoutLosingData()
    {
        database.RequireOwnedContainer();
        return database.RunAsync(async (options, ct) =>
        {
            await using var admin = new RetailFlowDbContext(options);
            await admin.Database.MigrateAsync("20261208183640_InitialReferenceAndAccess", ct);
            var store = MakeStore("PRIV-UPGRADE");
            admin.Stores.Add(store);
            await admin.SaveChangesAsync(ct);
            await RunScript(admin, "database-roles.sql", ct);
            await admin.Database.OpenConnectionAsync(ct);
            try
            {
                // Role ownership and migration rights are tested on the upgraded schema, without changing the existing data.
                await admin.Database.ExecuteSqlRawAsync("SET ROLE retailflow_migrator", ct);
                await admin.Database.MigrateAsync(ct);
                await RunScript(admin, "database-runtime-grants.sql", ct);
            }
            finally
            {
                await admin.Database.ExecuteSqlRawAsync("RESET ROLE", ct);
                await admin.Database.CloseConnectionAsync();
            }
            Assert.Equal(store.Id, await admin.Stores.Select(s => s.Id).SingleAsync(ct));
        });
    }

    [Fact]
    public async Task RestrictedInfrastructureAccountsRunBusinessWorkButCannotAdminister()
    {
        database.RequireOwnedContainer();
        await using var broker = new RabbitMqTestBroker();
        await broker.StartAsync();
        await database.RunAsync(async (adminOptions, ct) =>
        {
            await using var admin = new RetailFlowDbContext(adminOptions);
            await RunScript(admin, "database-roles.sql", ct);
            var options = new Dictionary<string, DbContextOptions<RetailFlowDbContext>>();
            foreach (var role in new[] { "migrator", "api", "worker", "recovery", "rebuild" })
            {
                var password = Guid.NewGuid().ToString("N");
                // Both identifiers and passwords here are generated test-only hexadecimal values or fixed role names.
                var passwordStatement = $"ALTER ROLE retailflow_{role} PASSWORD '{password}'";
                await admin.Database.ExecuteSqlRawAsync(passwordStatement, ct);
                var connection = new NpgsqlConnectionStringBuilder(admin.Database.GetConnectionString())
                {
                    Username = $"retailflow_{role}",
                    Password = password,
                    Pooling = false
                };
                var builder = new DbContextOptionsBuilder<RetailFlowDbContext>();
                builder.UseRetailFlowPostgres(connection.ConnectionString);
                options.Add(role, builder.Options);
            }

            await using var migrator = new RetailFlowDbContext(options["migrator"]);
            await migrator.Database.MigrateAsync(ct);
            await RunScript(migrator, "database-runtime-grants.sql", ct);
            await RunScript(migrator, "database-runtime-grants.sql", ct);
            Assert.Empty(await migrator.Database.GetPendingMigrationsAsync(ct));
            await Denied(migrator, "CREATE ROLE forbidden_migration_role", ct);
            await Denied(migrator, "CREATE SCHEMA unrelated", ct);
            foreach (var role in options.Keys.Where(role => role != "migrator"))
            {
                await using var runtime = new RetailFlowDbContext(options[role]);
                await Denied(runtime, "CREATE TABLE retailflow.forbidden (id int)", ct);
                await Denied(runtime, "CREATE TABLE public.forbidden (id int)", ct);
                await Denied(runtime, "ALTER TABLE retailflow.orders DISABLE TRIGGER ALL", ct);
                await Denied(runtime, "TRUNCATE retailflow.access_audit", ct);
                await Denied(runtime, "DELETE FROM retailflow.order_events", ct);
                await Denied(runtime, "DELETE FROM retailflow.__ef_migrations_history", ct);
                await Denied(runtime, "CREATE ROLE forbidden_runtime_role", ct);
                await Denied(runtime, "SET ROLE retailflow_migrator", ct);
            }

            await using var apiDb = new RetailFlowDbContext(options["api"]);
            await using var workerDb = new RetailFlowDbContext(options["worker"]);
            Assert.Equal(HealthStatus.Healthy, await PostgreSqlSchemaTests.ProbeAsync(apiDb.Database.GetConnectionString()!, ct));
            Assert.Equal(HealthStatus.Unhealthy, await PostgreSqlSchemaTests.ProbeAsync(workerDb.Database.GetConnectionString()!, ct));
            await using var recovery = new RetailFlowDbContext(options["recovery"]);
            await using var rebuildDb = new RetailFlowDbContext(options["rebuild"]);
            await Denied(apiDb, "UPDATE retailflow.outbox_events SET published_at = NULL", ct);
            await Denied(apiDb, "DELETE FROM retailflow.inventory_movements", ct);
            await Denied(workerDb, "UPDATE retailflow.users SET is_admin = true", ct);
            await Denied(workerDb, "UPDATE retailflow.products SET name = 'forbidden'", ct);
            await Denied(workerDb, "UPDATE retailflow.inventory SET on_hand = 0", ct);
            await Denied(workerDb, "DELETE FROM retailflow.order_analytics", ct);
            await Denied(workerDb, "SELECT * FROM retailflow.access_audit", ct);
            await Denied(recovery, "UPDATE retailflow.orders SET status = 'pending'", ct);
            await Denied(rebuildDb, "UPDATE retailflow.inventory SET on_hand = 0", ct);
            await Denied(apiDb, "CREATE TEMP TABLE forbidden (id int)", ct);

            var (storeId, subject) = await SeedOrderCreationAsync(admin, ct, onHand: 30);
            using var rsa = RSA.Create(2048);
            var key = new RsaSecurityKey(rsa) { KeyId = KeyId };
            var clock = new DatabaseClock { UtcNow = DateTime.UtcNow };
            await using var factory = new PostgreSqlApiFactory(apiDb, Issuer, Audience, key, AdminAcr,
                configureServices: services => services.ConfigureDbContext<RetailFlowDbContext>(o => o.AddInterceptors(clock)));
            using var client = factory.CreateClient();
            var api = new PolicyApi(client, key);
            var token = api.Token(subject);
            using var created = await SubmitOrderAsync(api, storeId, token, ct, "restricted-confirm");
            var confirmedId = (await ReadOrderJsonAsync(created, HttpStatusCode.Created, ct)).GetProperty("id").GetGuid();
            clock.UtcNow = await admin.Orders.Where(o => o.Id == confirmedId).Select(o => o.CreatedAtUtc).SingleAsync(ct);
            using var confirmed = await api.SendAsync(HttpMethod.Post, ConfirmRoute(confirmedId), token, ct);
            Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
            using var pending = await SubmitOrderAsync(api, storeId, token, ct, "restricted-expire");
            var expiredId = (await ReadOrderJsonAsync(pending, HttpStatusCode.Created, ct)).GetProperty("id").GetGuid();
            var order = await admin.Orders.AsNoTracking().SingleAsync(o => o.Id == expiredId, ct);
            clock.UtcNow = order.ExpiresAtUtc;
            var expiryOptions = new DbContextOptionsBuilder<RetailFlowDbContext>(options["worker"]).AddInterceptors(clock).Options;
            await using var expiryDb = new RetailFlowDbContext(expiryOptions);
            var expiry = new PostgresOrderClosure(expiryDb, expiryOptions);
            var candidate = Assert.Single(await expiry.FindDueOrdersAsync(null, 10, ct));
            Assert.Equal(OrderClosureOutcome.Closed, await expiry.ExpireAsync(candidate, ct));

            var workerUri = await broker.CreateRestrictedAccountAsync("worker", ct);
            using var worker = CreateBrokerOutageWorker(workerDb, workerUri);
            await worker.StartAsync(ct);
            try
            {
                await WaitForBrokerOutagePhaseAsync("restricted consumers", async token =>
                    await admin.ProcessedMessages.CountAsync(token), count => count == 6, ct);
            }
            finally
            {
                await worker.StopAsync(CancellationToken.None);
            }
            var report = await new PostgresAnalyticsRebuild(rebuildDb).RunAsync(Guid.NewGuid(),
                new AnalyticsRebuildRequest(rebuildDb.Database.GetDbConnection().Database, "fictional-operator", "TEST-1"), ct);
            Assert.True(report.Consistent);
            Assert.True(report.Applied);
        }, testTimeout: TimeSpan.FromMinutes(3));
    }

    private static async Task RunScript(RetailFlowDbContext db, string resource, CancellationToken ct)
    {
        using var reader = new StreamReader(typeof(AccessPolicyTests).Assembly.GetManifestResourceStream(resource)!);
        await db.Database.ExecuteSqlRawAsync(await reader.ReadToEndAsync(ct), ct);
    }

    private static async Task Denied(RetailFlowDbContext db, string sql, CancellationToken ct)
    {
        var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync(sql, ct));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }
}
