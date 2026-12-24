using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace RetailFlow.IntegrationTests;

internal sealed class SqlCapture(Func<string, bool> matches) : DbCommandInterceptor
{
    public ConcurrentQueue<(string Text, object?[] Parameters, bool InTransaction)> Commands { get; } = new();

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Capture(command);
        return ValueTask.FromResult(result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Capture(command);
        return ValueTask.FromResult(result);
    }

    private void Capture(DbCommand command)
    {
        if (matches(command.CommandText))
        {
            var values = command.Parameters.Cast<DbParameter>().Select(parameter => parameter.Value).ToArray();
            Commands.Enqueue((command.CommandText, values, command.Transaction is not null));
        }
    }
}
