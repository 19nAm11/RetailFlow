using RetailFlow.Infrastructure.Observability;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using RetailFlow.Infrastructure.Configuration;

namespace RetailFlow.Infrastructure.Health;

public sealed class PostgresHealthCheck(IOptions<DatabaseOptions> database, ILogger<PostgresHealthCheck> logger) : IHealthCheck
{
    // Check representative permissions for identity resolution, reservations and transactional dispatch.
    // PostgreSQL evaluates these catalog functions without reading business rows or attempting writes.
    private const string ProbeSql = """
        SELECT NOT pg_catalog.pg_is_in_recovery()
           AND pg_catalog.current_setting('transaction_read_only') = 'off'
           AND pg_catalog.has_table_privilege('retailflow.users', 'SELECT')
           AND pg_catalog.has_table_privilege('retailflow.orders', 'INSERT')
           AND pg_catalog.has_table_privilege('retailflow.inventory', 'UPDATE')
           AND pg_catalog.has_column_privilege('retailflow.outbox_events', 'trace_parent', 'INSERT')
        """;

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = new NpgsqlConnection(database.Value.ConnectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand(ProbeSql, connection);
            return await command.ExecuteScalarAsync(cancellationToken) is true
                ? HealthCheckResult.Healthy()
                : HealthCheckResult.Unhealthy();
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug((int)LogCode.ReadinessFailed, "PostgreSQL readiness probe failed with {FailureType}", OperationalLogging.Classify(exception));
            return HealthCheckResult.Unhealthy();
        }
    }
}
