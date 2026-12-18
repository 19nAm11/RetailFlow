using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace RetailFlow.IntegrationTests;

internal sealed class InventoryWriteProbe(string commandPrefix, int expectedAttempts) : DbCommandInterceptor
{
    public const string InitializeBalance = "INSERT INTO retailflow.inventory (";
    public const string LockBalance = "SELECT * FROM retailflow.inventory WHERE store_id";

    private readonly TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _attempts;

    public int Attempts => Volatile.Read(ref _attempts);

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await WaitForPeerAsync(command, cancellationToken);
        return result;
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        await WaitForPeerAsync(command, cancellationToken);
        return result;
    }

    private async Task WaitForPeerAsync(DbCommand command, CancellationToken cancellationToken)
    {
        if (command.CommandText.StartsWith(commandPrefix, StringComparison.Ordinal))
        {
            if (Interlocked.Increment(ref _attempts) == expectedAttempts)
            {
                _arrived.TrySetResult();
            }

            await _arrived.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
        }
    }
}
