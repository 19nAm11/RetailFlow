using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace RetailFlow.IntegrationTests;

// Hold the next commit after all writes, while PostgreSQL still owns the row locks.
internal sealed class OrderCommitGate : DbTransactionInterceptor
{
    private Pause? next;

    public Pause PauseNextCommit()
    {
        var pause = new Pause();
        if (Interlocked.CompareExchange(ref next, pause, null) is not null)
        {
            throw new InvalidOperationException("A commit pause is already pending.");
        }

        return pause;
    }

    public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
        TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref next, null) is { } pause)
        {
            await pause.WaitForReleaseAsync(cancellationToken);
        }

        return result;
    }

    internal sealed class Pause
    {
        private readonly TaskCompletionSource waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Waiting => waiting.Task;

        public void Open() => released.TrySetResult();

        internal Task WaitForReleaseAsync(CancellationToken ct)
        {
            waiting.TrySetResult();
            return released.Task.WaitAsync(ct);
        }
    }
}
