using System.Data;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Application.Events;

namespace RetailFlow.Infrastructure.Persistence;

public enum ProcessedMessageOutcome
{
    Committed,
    Duplicate,
    ConflictingEvent
}

public sealed class PostgresProcessedMessages(DbContextOptions<RetailFlowDbContext> options)
{
    /// <summary>Commits a receipt and any PostgreSQL effects written through the supplied context.</summary>
    public async Task<ProcessedMessageOutcome> ExecuteAsync(string consumerName, IntegrationEventEnvelope message,
        Func<RetailFlowDbContext, CancellationToken, Task>? apply = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumerName);
        await using var strategyContext = new RetailFlowDbContext(options);
        return await strategyContext.Database.CreateExecutionStrategy().ExecuteAsync(ExecuteAttemptAsync, cancellationToken);

        async Task<ProcessedMessageOutcome> ExecuteAttemptAsync(CancellationToken token)
        {
            await using var db = new RetailFlowDbContext(options);
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
            var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO retailflow.processed_messages (consumer_name, event_id, event_type, schema_version, processed_at, result_code)
                VALUES ({consumerName}, {message.EventId}, {message.EventType}, {message.SchemaVersion}, statement_timestamp(), 'processed')
                ON CONFLICT (consumer_name, event_id) DO NOTHING;
                """, token);

            if (inserted == 0)
            {
                // A competing insert may have committed while this one waited. Read from a new statement snapshot.
                var receipt = await db.ProcessedMessages.AsNoTracking()
                    .Where(row => row.ConsumerName == consumerName && row.EventId == message.EventId)
                    .Select(row => new { row.EventType, row.SchemaVersion })
                    .SingleAsync(token);
                return receipt.EventType == message.EventType && receipt.SchemaVersion == message.SchemaVersion
                    ? ProcessedMessageOutcome.Duplicate
                    : ProcessedMessageOutcome.ConflictingEvent;
            }

            if (apply is not null)
            {
                // This callback may be replayed after a rollback. Keep its effects in this transaction.
                await apply(db, token);
                await db.SaveChangesAsync(token);
            }

            await transaction.CommitAsync(token);
            return ProcessedMessageOutcome.Committed;
        }
    }
}
