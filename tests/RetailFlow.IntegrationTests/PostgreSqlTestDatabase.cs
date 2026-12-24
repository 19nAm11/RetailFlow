using Microsoft.EntityFrameworkCore;
using Npgsql;
using RetailFlow.Infrastructure.Persistence;
using Testcontainers.PostgreSql;
using Xunit;

namespace RetailFlow.IntegrationTests;

[CollectionDefinition(Name)]
public sealed class PostgreSqlTestCollection : ICollectionFixture<PostgreSqlTestDatabase>
{
    public const string Name = "PostgreSQL persistence";
}

public sealed class PostgreSqlTestDatabase : IAsyncLifetime
{
    private PostgreSqlContainer? _container;
    private string _connectionString = null!;

    public async Task InitializeAsync()
    {
        var localConnection = Environment.GetEnvironmentVariable("RETAILFLOW_TEST_POSTGRES");
        if (!string.IsNullOrWhiteSpace(localConnection))
        {
            _connectionString = localConnection;
            return;
        }

        _container = new PostgreSqlBuilder(TestImages.Postgres)
            .WithDatabase("postgres")
            .WithCreateParameterModifier(p => p.HostConfig!.PortBindings!["5432/tcp"][0].HostIP = "127.0.0.1")
            .WithPassword(Guid.NewGuid().ToString("N"))
            .Build();

        using var startupTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await _container.StartAsync(startupTimeout.Token);
        _connectionString = _container.GetConnectionString();
    }

    public async Task DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    internal void RequireOwnedContainer()
    {
        if (_container is null || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RETAILFLOW_TEST_RABBITMQ")))
        {
            throw new InvalidOperationException("Fault tests require disposable Testcontainers. Clear both external service overrides.");
        }
    }

    public Task RunMigratedAsync(Func<RetailFlowDbContext, CancellationToken, Task> test,
        int? maxPoolSize = null, TimeSpan? testTimeout = null) =>
        RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync(ct);
            await test(db, ct);
        }, maxPoolSize, testTimeout);

    // Migration and upgrade tests need to control the initial schema themselves.
    public async Task RunAsync(Func<DbContextOptions<RetailFlowDbContext>, CancellationToken, Task> test,
        int? maxPoolSize = null, TimeSpan? testTimeout = null)
    {
        var databaseName = $"retailflow_test_{Guid.NewGuid():N}";
        using var timeout = new CancellationTokenSource(testTimeout ?? TimeSpan.FromSeconds(60));
        var connection = new NpgsqlConnectionStringBuilder(_connectionString) { Pooling = false };
        await using var admin = new NpgsqlConnection(connection.ConnectionString);
        await admin.OpenAsync(timeout.Token);
        await using (var create = new NpgsqlCommand($"CREATE DATABASE {databaseName} TEMPLATE template0", admin))
        {
            await create.ExecuteNonQueryAsync(timeout.Token);
        }

        try
        {
            connection.Database = databaseName;
            if (maxPoolSize is { } size)
            {
                connection.Pooling = true;
                connection.MaxPoolSize = size;
            }

            var options = new DbContextOptionsBuilder<RetailFlowDbContext>();
            options.UseRetailFlowPostgres(connection.ConnectionString);
            await test(options.Options, timeout.Token);
        }
        finally
        {
            if (connection.Pooling)
            {
                using var pool = new NpgsqlConnection(connection.ConnectionString);
                NpgsqlConnection.ClearPool(pool);
            }

            await using var drop = new NpgsqlCommand($"DROP DATABASE {databaseName}", admin);
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await drop.ExecuteNonQueryAsync(cleanup.Token);
        }
    }

    internal static async Task WaitForBlockedStatementsAsync(RetailFlowDbContext db, string statement,
        CancellationToken cancellationToken, int minimumCount = 1)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (!await db.Database.SqlQuery<bool>($"""
            SELECT (
                SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid()
                    AND wait_event_type = 'Lock' AND strpos(query, {statement}) > 0
            ) >= {minimumCount} AS "Value"
            """).SingleAsync(timeout.Token))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(25), timeout.Token);
        }
    }
}
