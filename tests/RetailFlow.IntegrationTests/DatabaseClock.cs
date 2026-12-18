using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using NpgsqlTypes;

namespace RetailFlow.IntegrationTests;

// Substitute the time returned by the server query while exercising the real PostgreSQL transaction.
internal sealed class DatabaseClock : DbCommandInterceptor
{
    private long ticks;
    public DateTime UtcNow { set => Interlocked.Exchange(ref ticks, value.Ticks); }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
        CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        if (command.CommandText.Contains("SELECT clock_timestamp() AS \"Value\"", StringComparison.Ordinal))
        {
            command.CommandText = command.CommandText.Replace("clock_timestamp()", "@order_test_now", StringComparison.Ordinal);
            command.Parameters.Add(new NpgsqlParameter("order_test_now", NpgsqlDbType.TimestampTz)
            {
                Value = new DateTime(Interlocked.Read(ref ticks), DateTimeKind.Utc)
            });
        }

        return ValueTask.FromResult(result);
    }
}
