using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Health;
using RetailFlow.Infrastructure.Persistence;
using Xunit;

namespace RetailFlow.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
[Trait("Category", "PostgreSql")]
public sealed class PostgreSqlSchemaTests(PostgreSqlTestDatabase database)
{
    [Fact]
    public Task PostgreSqlReadinessRejectsAnEmptySchemaAndReadOnlySessionsWithoutChangingData() =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var connection = db.Database.GetConnectionString()!;
            Assert.Equal(HealthStatus.Unhealthy, await ProbeAsync(connection, ct));
            Assert.Empty(await db.Database.GetAppliedMigrationsAsync(ct));
            Assert.False(await db.Database.SqlQueryRaw<bool>(
                """SELECT EXISTS (SELECT FROM pg_catalog.pg_namespace WHERE nspname = 'retailflow') AS "Value" """).SingleAsync(ct));

            await db.Database.MigrateAsync(ct);
            Assert.Equal(HealthStatus.Healthy, await ProbeAsync(connection, ct));
            var readOnly = new NpgsqlConnectionStringBuilder(connection)
            {
                Pooling = false,
                Options = "-c default_transaction_read_only=on"
            };
            Assert.Equal(HealthStatus.Unhealthy, await ProbeAsync(readOnly.ConnectionString, ct));
            Assert.Equal(HealthStatus.Healthy, await ProbeAsync(connection, ct));
            Assert.Empty(await db.Orders.AsNoTracking().ToListAsync(ct));
            Assert.Empty(await db.OutboxEvents.AsNoTracking().ToListAsync(ct));
        });

    internal static async Task<HealthStatus> ProbeAsync(string connection, CancellationToken ct)
    {
        var probe = new PostgresHealthCheck(Options.Create(new DatabaseOptions { ConnectionString = connection }),
            NullLogger<PostgresHealthCheck>.Instance);
        var result = await probe.CheckHealthAsync(new HealthCheckContext(), ct);
        return result.Status;
    }

    [Fact]
    public Task CanQueryPostgreSqlThroughTheRegisteredContext() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var isolated = new RetailFlowDbContext(options);
            await using var services = PersistenceTests.CreateServices(isolated.Database.GetConnectionString()!);
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<RetailFlowDbContext>();

            var result = await db.Database.SqlQueryRaw<int>("SELECT 1 AS \"Value\"").SingleAsync(cancellationToken);

            Assert.Equal(1, result);
        });

    [Fact]
    public Task MigrationsInitializeAnEmptyDatabaseAndCanBeRunAgain() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);

            Assert.Empty(await ReadSchemaTablesAsync(db, cancellationToken));
            Assert.Empty(await db.Database.GetAppliedMigrationsAsync(cancellationToken));
            var configuredMigrations = db.Database.GetMigrations().ToArray();
            Assert.NotEmpty(configuredMigrations);

            await db.Database.MigrateAsync(cancellationToken);

            Assert.Equal(new[]
            {
                "__ef_migrations_history", "access_audit", "analytics_rebuild_runs", "idempotency_records", "inventory",
                "inventory_movements", "order_analytics", "order_events", "order_items", "orders", "outbox_events",
                "pending_user_access", "processed_messages", "products", "stock_reservations", "store_memberships", "stores", "users"
            }, await ReadSchemaTablesAsync(db, cancellationToken));
            Assert.Equal(configuredMigrations, await db.Database.GetAppliedMigrationsAsync(cancellationToken));

            await db.Database.MigrateAsync(cancellationToken);

            Assert.Equal(configuredMigrations, await db.Database.GetAppliedMigrationsAsync(cancellationToken));
            Assert.Empty(await db.Database.GetPendingMigrationsAsync(cancellationToken));
        });

    [Fact]
    public Task EachScenarioGetsItsOwnDatabaseAndDropsItAfterUse() =>
        database.RunAsync(async (outerOptions, cancellationToken) =>
        {
            await using var outer = new RetailFlowDbContext(outerOptions);
            await outer.Database.MigrateAsync(cancellationToken);
            var outerName = outer.Database.GetDbConnection().Database;
            var innerName = string.Empty;

            await database.RunAsync(async (innerOptions, innerToken) =>
            {
                await using var inner = new RetailFlowDbContext(innerOptions);
                innerName = inner.Database.GetDbConnection().Database;
                Assert.NotEqual(outerName, innerName);
                Assert.Empty(await ReadSchemaTablesAsync(inner, innerToken));
            });

            var innerExists = await outer.Database.SqlQuery<bool>($"""
                SELECT EXISTS (SELECT FROM pg_catalog.pg_database WHERE datname = {innerName}) AS "Value"
                """).SingleAsync(cancellationToken);
            Assert.False(innerExists);
            Assert.NotEmpty(await outer.Database.GetAppliedMigrationsAsync(cancellationToken));
        });

    [Fact]
    public Task MigratedScenarioDropsItsPooledDatabaseEvenWhenTheTestThrows() =>
        database.RunAsync(async (options, ct) =>
        {
            await using var observer = new RetailFlowDbContext(options);
            var failedDatabase = string.Empty;
            var expected = new InvalidOperationException("Deliberate scenario failure");

            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                database.RunMigratedAsync(async (db, token) =>
                {
                    failedDatabase = db.Database.GetDbConnection().Database;
                    Assert.True(db.Database.IsNpgsql());
                    Assert.NotEmpty(await db.Database.GetAppliedMigrationsAsync(token));
                    Assert.Empty(await db.Database.GetPendingMigrationsAsync(token));
                    Assert.Empty(await db.Inventory.AsNoTracking().ToListAsync(token));
                    throw expected;
                }, maxPoolSize: 2));

            Assert.Same(expected, failure);
            Assert.False(await observer.Database.SqlQuery<bool>($"""
                SELECT EXISTS (SELECT FROM pg_catalog.pg_database WHERE datname = {failedDatabase}) AS "Value"
                """).SingleAsync(ct));
        });

    private static Task<List<string>> ReadSchemaTablesAsync(RetailFlowDbContext db, CancellationToken cancellationToken) =>
        db.Database.SqlQueryRaw<string>("""
            SELECT table_name::text AS "Value"
            FROM information_schema.tables
            WHERE table_schema = 'retailflow' AND table_type = 'BASE TABLE'
            ORDER BY table_name COLLATE "C"
            """).ToListAsync(cancellationToken);
}
