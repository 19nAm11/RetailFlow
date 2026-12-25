using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace RetailFlow.Infrastructure.Persistence;

public sealed record OutboxDelivery(Guid EventId, Guid AggregateId, string EventType, int SchemaVersion, DateTime OccurredAtUtc,
    string Payload, int AttemptCount, bool Quarantined, string? TraceParent = null);

public sealed record OutboxBacklog(long Unpublished, long Quarantined, double OldestUnpublishedSeconds, double OldestPendingSeconds);

public sealed class PostgresOutboxDispatch(RetailFlowDbContext db)
{
    // Check the lease against database time after locking. A transaction that waited for the row may have expired.
    private const string LockOwnedClaims = """
        WITH owned AS MATERIALIZED (
            SELECT event_id, dispatch_after_at FROM retailflow.outbox_events
            WHERE event_id = ANY (@eventIds) AND claim_token = @claimToken
                AND published_at IS NULL AND quarantined_at IS NULL
            ORDER BY event_id FOR UPDATE
        )
        UPDATE retailflow.outbox_events AS e SET
        """ + "\n";

    private const string CheckLease = "\n" + """
        FROM owned WHERE e.event_id = owned.event_id AND owned.dispatch_after_at > clock_timestamp()
        """;

    public Task<OutboxBacklog> ReadBacklogAsync(CancellationToken cancellationToken) =>
        db.Database.SqlQueryRaw<OutboxBacklog>("""
            SELECT count(*) AS "Unpublished",
                count(*) FILTER (WHERE quarantined_at IS NOT NULL) AS "Quarantined",
                greatest(0, extract(epoch FROM statement_timestamp() - min(occurred_at)))::double precision AS "OldestUnpublishedSeconds",
                greatest(0, extract(epoch FROM statement_timestamp() - (min(occurred_at) FILTER (WHERE quarantined_at IS NULL))))::double precision AS "OldestPendingSeconds"
            FROM retailflow.outbox_events WHERE published_at IS NULL
            """).SingleAsync(cancellationToken);

    public async Task<List<OutboxDelivery>> ClaimAsync(Guid claimToken, int batchSize, int maxAttempts, TimeSpan lease,
        CancellationToken cancellationToken)
    {
        // A single autocommit statement selects and claims the batch. Read using Npgsql directly so that an
        // ambiguous commit isn't automatically retried as a second claim of another batch.
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = new NpgsqlCommand("""
                WITH due AS (
                    SELECT event_id, dispatch_after_at FROM retailflow.outbox_events
                    WHERE published_at IS NULL AND quarantined_at IS NULL AND dispatch_after_at <= statement_timestamp()
                    ORDER BY dispatch_after_at, event_id
                    LIMIT $1 FOR UPDATE SKIP LOCKED
                ), updated AS (
                    UPDATE retailflow.outbox_events AS e
                    SET claim_token = CASE WHEN e.attempt_count < $2 THEN $3 ELSE NULL END,
                        claimed_at = CASE WHEN e.attempt_count < $2 THEN statement_timestamp() ELSE NULL END,
                        dispatch_after_at = CASE WHEN e.attempt_count < $2 THEN statement_timestamp() + $4 ELSE e.dispatch_after_at END,
                        quarantined_at = CASE WHEN e.attempt_count >= $2 THEN statement_timestamp() ELSE NULL END,
                        last_error_code = CASE WHEN e.attempt_count >= $2 THEN 'retry_budget_exhausted' ELSE e.last_error_code END,
                        attempt_count = CASE WHEN e.attempt_count < $2 THEN e.attempt_count + 1 ELSE e.attempt_count END
                    FROM due WHERE e.event_id = due.event_id
                    RETURNING e.event_id, e.aggregate_id, e.event_type, e.schema_version, e.occurred_at,
                        e.payload, e.attempt_count, e.quarantined_at IS NOT NULL AS quarantined, e.trace_parent
                )
                SELECT updated.* FROM updated JOIN due USING (event_id) ORDER BY due.dispatch_after_at, due.event_id
                """, (NpgsqlConnection)db.Database.GetDbConnection()) { CommandTimeout = 5 };
            command.Parameters.AddWithValue(batchSize);
            command.Parameters.AddWithValue(maxAttempts);
            command.Parameters.AddWithValue(claimToken);
            command.Parameters.AddWithValue(lease);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var batch = new List<OutboxDelivery>();
            while (await reader.ReadAsync(cancellationToken))
            {
                batch.Add(new OutboxDelivery(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt32(3),
                    reader.GetDateTime(4), reader.GetString(5), reader.GetInt32(6), reader.GetBoolean(7), reader.IsDBNull(8) ? null : reader.GetString(8)));
            }

            return batch;
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    public Task<int> RenewClaimAsync(Guid eventId, Guid claimToken, TimeSpan lease, CancellationToken cancellationToken) =>
        UpdateOwnedClaimsAsync(LockOwnedClaims + "dispatch_after_at = greatest(e.dispatch_after_at, clock_timestamp() + @lease)" + CheckLease,
            claimToken, [eventId], cancellationToken, new NpgsqlParameter("lease", lease));

    public Task<int> MarkPublishedAsync(Guid eventId, Guid claimToken, CancellationToken cancellationToken) =>
        UpdateOwnedClaimsAsync(LockOwnedClaims + """
            published_at = greatest(e.occurred_at, clock_timestamp()), claim_token = NULL, claimed_at = NULL, last_error_code = NULL
            """ + CheckLease, claimToken, [eventId], cancellationToken);

    public Task<int> MarkFailedAsync(Guid eventId, Guid claimToken, string errorCode, bool quarantine, TimeSpan delay,
        CancellationToken cancellationToken) =>
        UpdateOwnedClaimsAsync(LockOwnedClaims + """
            claim_token = NULL, claimed_at = NULL, last_error_code = @errorCode,
            dispatch_after_at = greatest(e.occurred_at, clock_timestamp()) + @delay,
            quarantined_at = CASE WHEN @quarantine THEN greatest(e.occurred_at, clock_timestamp()) ELSE NULL END
            """ + CheckLease, claimToken, [eventId], cancellationToken, new NpgsqlParameter("errorCode", errorCode), new NpgsqlParameter("delay", delay),
            new NpgsqlParameter("quarantine", quarantine));

    public Task<int> ReleaseUnattemptedAsync(Guid claimToken, Guid[] eventIds, TimeSpan delay, CancellationToken cancellationToken) =>
        UpdateOwnedClaimsAsync(LockOwnedClaims + """
            claim_token = NULL, claimed_at = NULL, attempt_count = e.attempt_count - 1,
            dispatch_after_at = greatest(e.occurred_at, clock_timestamp()) + @delay
            """ + CheckLease, claimToken, eventIds, cancellationToken, new NpgsqlParameter("delay", delay));

    private Task<int> UpdateOwnedClaimsAsync(string sql, Guid claimToken, Guid[] eventIds,
        CancellationToken cancellationToken, params NpgsqlParameter[] parameters) =>
        db.Database.ExecuteSqlRawAsync(sql,
            [new NpgsqlParameter("eventIds", eventIds), new NpgsqlParameter("claimToken", claimToken), .. parameters],
            cancellationToken);
}
