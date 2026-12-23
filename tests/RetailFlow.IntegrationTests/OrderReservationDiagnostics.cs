using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using RetailFlow.Api.Orders;
using RetailFlow.Infrastructure.Persistence;

namespace RetailFlow.IntegrationTests;

// Test-host only. Retain the fixture key, product IDs and error classifications, never SQL or credentials.
internal sealed class OrderReservationDiagnostics
{
    internal sealed record Signal(string Key, string Kind, string? SqlState, string? ErrorType);

    private readonly ConcurrentDictionary<string, ConcurrentQueue<Guid>> _updates = new();
    private readonly ConcurrentQueue<Signal> _signals = new();

    public Signal[] Signals => _signals.ToArray();
    public int Retries => _signals.Count(s => s.Kind == "retry");
    public int Deadlocks => _signals.Count(s => s.Kind == "deadlock");
    public int Timeouts => _signals.Count(s => s.Kind == "timeout");
    public Guid[] Updates(string key) => _updates.TryGetValue(key, out var updates) ? updates.ToArray() : [];

    public void Configure(IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.ConfigureDbContext<RetailFlowDbContext>((provider, options) =>
        {
            var request = provider.GetRequiredService<IHttpContextAccessor>().HttpContext?.Request;
            var key = request?.Headers[CreateOrderRequest.IdempotencyHeader].ToString();
            if (string.IsNullOrEmpty(key))
            {
                return;
            }

            options.LogTo((id, _) => id == RelationalEventId.CommandExecuting || id == RelationalEventId.CommandError ||
                id == RelationalEventId.TransactionError || id == RelationalEventId.ConnectionError ||
                id == RelationalEventId.CommandCanceled || id == CoreEventId.ExecutionStrategyRetrying,
                data => Observe(key, data));
        });
    }

    private void Observe(string key, EventData data)
    {
        if (data is ExecutionStrategyEventData retry)
        {
            Record(key, retry.ExceptionsEncountered[^1], retrying: true);
        }
        else if (data is IErrorEventData error)
        {
            Record(key, error.Exception, retrying: false);
        }
        else if (data.EventId == RelationalEventId.CommandCanceled)
        {
            _signals.Enqueue(new(key, "cancelled", null, null));
        }
        else if (data is CommandEventData command &&
            command.Command.CommandText.StartsWith("UPDATE retailflow.inventory", StringComparison.Ordinal))
        {
            // The conditional reservation UPDATE binds the store UUID followed by the product UUID.
            var product = command.Command.Parameters.Cast<DbParameter>().Select(p => p.Value).OfType<Guid>().LastOrDefault();
            _updates.GetOrAdd(key, _ => new()).Enqueue(product);
        }
    }

    private void Record(string key, Exception error, bool retrying)
    {
        var cause = error.GetBaseException();
        var state = (cause as PostgresException)?.SqlState;
        var kind = retrying ? "retry" : state switch
        {
            PostgresErrorCodes.DeadlockDetected => "deadlock",
            PostgresErrorCodes.LockNotAvailable => "timeout",
            PostgresErrorCodes.QueryCanceled when cause is PostgresException pg &&
                pg.MessageText.Contains("statement timeout", StringComparison.OrdinalIgnoreCase) => "timeout",
            PostgresErrorCodes.QueryCanceled => "cancelled",
            _ when cause is TimeoutException => "timeout",
            _ => "error"
        };
        _signals.Enqueue(new(key, kind, state, cause.GetType().Name));
    }
}
