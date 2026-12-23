using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Persistence;

namespace RetailFlow.IntegrationTests;

// Only installed in the disposable k6 server. EXPLAIN filters can contain synthetic fixture values.
internal sealed class PostgresLoadDiagnostics(bool prepareStatements) : DbCommandInterceptor
{
    private readonly ConcurrentDictionary<string, NpgsqlParameter[]> examples = new();
    private volatile bool recording;
    private readonly TransactionTimer transactions = new();

    public void Configure(IServiceCollection services)
    {
        services.ConfigureDbContext<RetailFlowDbContext>(o => o.AddInterceptors(this, transactions));
        if (prepareStatements)
        {
            services.PostConfigure<DatabaseOptions>(options => options.ConnectionString =
                new NpgsqlConnectionStringBuilder(options.ConnectionString)
                {
                    MaxAutoPrepare = 32,
                    AutoPrepareMinUsages = 5
                }.ConnectionString);
        }
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
        CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        var sql = command.CommandText.Trim();
        if (recording && sql.StartsWith("SELECT ", StringComparison.OrdinalIgnoreCase) && !sql.Contains(';') &&
            !sql.Contains("FOR UPDATE", StringComparison.OrdinalIgnoreCase) &&
            !sql.Contains("FOR SHARE", StringComparison.OrdinalIgnoreCase))
        {
            examples.GetOrAdd(sql, _ => command.Parameters.Cast<NpgsqlParameter>().Select(p => p.Clone()).ToArray());
        }
        return ValueTask.FromResult(result);
    }

    private sealed class TransactionTimer : DbTransactionInterceptor
    {
        private readonly ConcurrentDictionary<Guid, long> starts = new();
        public ConcurrentQueue<double> Milliseconds { get; } = new();

        public override ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection,
            TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            starts[eventData.TransactionId] = Stopwatch.GetTimestamp();
            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (starts.TryRemove(eventData.TransactionId, out var start))
            {
                Milliseconds.Enqueue(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            return Task.CompletedTask;
        }

        public override Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            starts.TryRemove(eventData.TransactionId, out _);
            return Task.CompletedTask;
        }
    }

    public async Task<int> MeasureAsync(string connectionString, string output, Func<Task<int>> run)
    {
        var monitor = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false, ApplicationName = "k6-monitor" };
        await using var db = new NpgsqlConnection(monitor.ConnectionString);
        await db.OpenAsync();
        await using var setup = new NpgsqlCommand("""
            CREATE EXTENSION pg_stat_statements;
            SET pg_stat_statements.track = 'none';
            ANALYZE;
            SELECT pg_stat_statements_reset();
            """, db);
        await setup.ExecuteNonQueryAsync();
        var before = await DatabaseAsync(db);
        transactions.Milliseconds.Clear();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        var sampling = SampleAsync(db, timer);
        int exit;
        try
        {
            recording = true;
            exit = await run();
        }
        finally
        {
            recording = false;
            timer.Dispose();
            await sampling;
        }

        var statements = await JsonAsync(db, """
            SELECT json_agg(s ORDER BY exec_ms + plan_ms DESC) FROM (
              SELECT toplevel, calls, plans, rows, total_plan_time AS plan_ms, total_exec_time AS exec_ms,
                     mean_exec_time AS mean_ms, max_exec_time AS max_ms, shared_blks_hit AS hits,
                     shared_blks_read AS reads, temp_blks_written AS temp_written, wal_bytes, query
              FROM pg_stat_statements WHERE dbid = (SELECT oid FROM pg_database WHERE datname = current_database())
            ) s
            """);
        var after = await DatabaseAsync(db);
        var plans = new Dictionary<string, List<string>>();
        await using (var tx = await db.BeginTransactionAsync())
        {
            await using var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", db, tx);
            await readOnly.ExecuteNonQueryAsync();
            foreach (var (sql, parameters) in examples.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, TIMING OFF) " + sql, db, tx);
                explain.Parameters.AddRange(parameters);
                await using var reader = await explain.ExecuteReaderAsync();
                var lines = plans[sql] = new();
                while (await reader.ReadAsync())
                {
                    lines.Add(reader.GetString(0));
                }
            }
            await tx.RollbackAsync();
        }

        await File.WriteAllTextAsync(Path.Combine(output, "postgres.json"), JsonSerializer.Serialize(new
        {
            before,
            after,
            activity = await sampling,
            committedTransactionMs = transactions.Milliseconds.Order().ToArray(),
            statements,
            plans
        }, new JsonSerializerOptions { WriteIndented = true }));
        return exit;
    }

    private static async Task<object> SampleAsync(NpgsqlConnection db, PeriodicTimer timer)
    {
        await using var command = new NpgsqlCommand("""
            SELECT count(*), count(*) FILTER (WHERE wait_event_type='Lock'),
                   count(*) FILTER (WHERE state='idle in transaction'),
                   coalesce(max(extract(epoch FROM clock_timestamp()-xact_start)*1000),0)::float8
            FROM pg_stat_activity WHERE datname=current_database() AND backend_type='client backend'
              AND pid<>pg_backend_pid() AND xact_start IS NOT NULL
            """, db);
        long samples = 0, transactions = 0, lockWaits = 0, idle = 0;
        double maxAgeMs = 0;
        while (await timer.WaitForNextTickAsync())
        {
            await using var reader = await command.ExecuteReaderAsync();
            await reader.ReadAsync();
            samples++;
            transactions += reader.GetInt64(0);
            lockWaits += reader.GetInt64(1);
            idle += reader.GetInt64(2);
            maxAgeMs = Math.Max(maxAgeMs, reader.GetDouble(3));
        }
        return new { samples, transactions, lockWaits, idle, maxAgeMs };
    }

    private static Task<JsonElement> DatabaseAsync(NpgsqlConnection db) => JsonAsync(db, """
        SELECT row_to_json(d) FROM (
          SELECT deadlocks, temp_bytes, blk_read_time, blk_write_time, current_setting('fsync') AS fsync,
                 current_setting('server_version') AS version
          FROM pg_stat_database WHERE datname=current_database()
        ) d
        """);

    private static async Task<JsonElement> JsonAsync(NpgsqlConnection db, string sql)
    {
        await using var command = new NpgsqlCommand(sql, db);
        return JsonSerializer.Deserialize<JsonElement>((string)(await command.ExecuteScalarAsync())!);
    }
}
