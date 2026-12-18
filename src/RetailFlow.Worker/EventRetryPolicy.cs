using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace RetailFlow.Worker;

internal static class EventRetryPolicy
{
    public static bool IsTransient(Exception error) => error switch
    {
        DbUpdateException or RetryLimitExceededException when error.InnerException is { } cause => IsTransient(cause),
        PostgresException postgres => postgres.IsTransient ||
            postgres.SqlState is PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.QueryCanceled,
        NpgsqlException database => database.IsTransient,
        IOException or SocketException or TimeoutException => true,
        OperationCanceledException { InnerException: TimeoutException } => true,
        _ => false
    };

    public static TimeSpan? GetDelay(bool redelivered, IDictionary<string, object?>? headers)
    {
        if (!redelivered)
        {
            return TimeSpan.FromSeconds(1);
        }

        // A redelivery without a valid quorum failure count has no reliable retry budget.
        if (headers is null || !headers.TryGetValue("x-delivery-count", out var value))
        {
            return null;
        }

        var failures = value switch
        {
            long count => count,
            int count => count,
            short count => count,
            _ => -1L
        };

        return failures switch
        {
            1 => TimeSpan.FromSeconds(2),
            2 => TimeSpan.FromSeconds(4),
            _ => null
        };
    }
}
