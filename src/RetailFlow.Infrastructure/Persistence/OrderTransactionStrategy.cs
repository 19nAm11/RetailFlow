using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace RetailFlow.Infrastructure.Persistence;

public sealed class OrderTransactionBusyException(Exception innerException)
    : Exception("The order transaction could not be completed within its database retry or timeout limits.", innerException);

internal sealed class OrderTransactionStrategy(RetailFlowDbContext context)
    : ExecutionStrategy(context, maxRetryCount: 2, maxRetryDelay: TimeSpan.FromMilliseconds(250))
{
    public async Task<TResult> ExecuteOrderAsync<TResult>(Func<CancellationToken, Task<TResult>> attempt, CancellationToken cancellationToken)
    {
        try
        {
            return await this.ExecuteAsync(attempt, cancellationToken);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested && IsBusy(error))
        {
            throw new OrderTransactionBusyException(error);
        }
    }

    public static Task SetTimeoutsAsync(RetailFlowDbContext db, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlRawAsync("""
            SET LOCAL lock_timeout = '3s';
            SET LOCAL statement_timeout = '10s';
            """, cancellationToken);

    protected override bool ShouldRetryOn(Exception exception) =>
        exception is PostgresException
        {
            SqlState: PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure
        };

    private static bool IsBusy(Exception exception)
    {
        var cause = exception is RetryLimitExceededException { InnerException: { } lastFailure } ? lastFailure : exception;
        return CallOnWrappedException(cause, error => error is PostgresException
        {
            SqlState: PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure
                or PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.QueryCanceled
        });
    }
}
