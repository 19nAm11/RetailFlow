using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace RetailFlow.Infrastructure.Persistence;

public sealed record AnalyticsRebuildRequest(string ExpectedDatabase, string OperatorName, string Ticket);

public sealed record AnalyticsRebuildReport(Guid RunId, string Database, string DatabaseUser, DateTime SnapshotAtUtc, string Snapshot,
    long Orders, long ConfirmedOrders, string CompletedSalesUsd, long InventoryRows, long OrderMismatches, long InventoryMismatches,
    long MissingActiveReservations, long TerminalMovementMismatches, long MissingTerminalMovements, long UnverifiedTerminalItems,
    long MissingEventIds, long ProjectionDifferences, bool Applied)
{
    public bool Consistent => OrderMismatches == 0 && InventoryMismatches == 0 && MissingActiveReservations == 0 &&
        TerminalMovementMismatches == 0 && MissingTerminalMovements == 0;
}

public sealed class PostgresAnalyticsRebuild(RetailFlowDbContext db)
{
    private const string DifferenceCount = """
        SELECT count(*) FROM pg_temp.analytics_rebuild_stage s FULL JOIN retailflow.order_analytics a USING (order_id, store_id)
        WHERE (s.status, s.created_at, s.state_changed_at, s.completed_sales_amount, s.last_event_id)
            IS DISTINCT FROM (a.status, a.created_at, a.state_changed_at, a.completed_sales_amount, a.last_event_id)
        """;

    public async Task<AnalyticsRebuildReport> RunAsync(Guid runId, AnalyticsRebuildRequest? apply, CancellationToken ct)
    {
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        if (apply is not null && (!string.Equals(apply.ExpectedDatabase, connection.Database, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(apply.OperatorName) || apply.OperatorName.Length > 128 ||
            apply.Ticket.Length is < 1 or > 80 || !apply.Ticket.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')))
        {
            throw new InvalidOperationException("Analytics rebuild requires the exact database name, an operator, and a change ticket.");
        }

        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            await ExecuteAsync("SET LOCAL lock_timeout = '3s'", transaction, ct);
            await ExecuteAsync("SET LOCAL search_path = pg_catalog, pg_temp", transaction, ct);
            await ExecuteAsync("SET LOCAL row_security = off", transaction, ct);
            if (apply is not null)
            {
                // Fence projection writers before PostgreSQL takes the source snapshot. Ordinary readers can continue.
                await ExecuteAsync("LOCK TABLE retailflow.order_analytics IN SHARE ROW EXCLUSIVE MODE", transaction, ct);
            }

            var snapshot = await ReadSnapshotAsync(transaction, ct);
            await ExecuteAsync(Stage, transaction, ct);
            var report = await ReadReportAsync(runId, snapshot, transaction, ct);
            if (apply is null || !report.Consistent)
            {
                return report;
            }

            if (report.ProjectionDifferences != 0)
            {
                await ExecuteAsync(Publish, transaction, ct);
                if ((long)(await ScalarAsync(DifferenceCount, transaction, ct))! != 0)
                {
                    throw new InvalidOperationException("Rebuilt analytics differs from the verified staging rows.");
                }
            }

            report = report with { Applied = true };
            await using var audit = Command("""
                INSERT INTO retailflow.analytics_rebuild_runs (run_id, snapshot_at, completed_at, operator_name, ticket, report)
                VALUES (@run_id, @snapshot_at, greatest(@snapshot_at, statement_timestamp()), @operator_name, @ticket, @report)
                """, transaction);
            audit.Parameters.AddWithValue("run_id", runId);
            audit.Parameters.AddWithValue("snapshot_at", report.SnapshotAtUtc);
            audit.Parameters.AddWithValue("operator_name", apply.OperatorName);
            audit.Parameters.AddWithValue("ticket", apply.Ticket);
            audit.Parameters.AddWithValue("report", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(report));
            await audit.ExecuteNonQueryAsync(ct);
            await transaction.CommitAsync(ct);
            return report;
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private sealed record SourceSnapshot(string Database, string User, DateTime AtUtc, string Id);

    private static async Task<SourceSnapshot> ReadSnapshotAsync(NpgsqlTransaction transaction, CancellationToken ct)
    {
        await using var command = Command("SELECT current_database()::text, session_user::text, statement_timestamp(), pg_current_snapshot()::text",
            transaction);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, ct);
        await reader.ReadAsync(ct);
        return new(reader.GetString(0), reader.GetString(1), reader.GetDateTime(2), reader.GetString(3));
    }

    private static async Task<AnalyticsRebuildReport> ReadReportAsync(Guid runId, SourceSnapshot snapshot,
        NpgsqlTransaction transaction, CancellationToken ct)
    {
        await using var command = Command(Checks, transaction);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SingleRow, ct);
        if (!await reader.ReadAsync(ct))
        {
            throw new InvalidOperationException("Analytics rebuild checks did not return a report.");
        }

        return new(runId, snapshot.Database, snapshot.User, snapshot.AtUtc, snapshot.Id,
            reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetInt64(3),
            reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7), reader.GetInt64(8), reader.GetInt64(9),
            reader.GetInt64(10), reader.GetInt64(11), Applied: false);
    }

    private static async Task ExecuteAsync(string sql, NpgsqlTransaction transaction, CancellationToken ct)
    {
        await using var command = Command(sql, transaction);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<object?> ScalarAsync(string sql, NpgsqlTransaction transaction, CancellationToken ct)
    {
        await using var command = Command(sql, transaction);
        return await command.ExecuteScalarAsync(ct);
    }

    private static NpgsqlCommand Command(string sql, NpgsqlTransaction transaction) => new(sql, transaction.Connection, transaction) { CommandTimeout = 120 };

    private const string Stage = """
        CREATE TEMP TABLE analytics_rebuild_stage (LIKE retailflow.order_analytics INCLUDING CONSTRAINTS,
            PRIMARY KEY (order_id, store_id)) ON COMMIT DROP;
        INSERT INTO pg_temp.analytics_rebuild_stage
            (order_id, store_id, status, created_at, state_changed_at, completed_sales_amount, last_event_id)
        SELECT o.id, o.store_id, CASE WHEN o.status = 'pending' THEN 'reserved' ELSE o.status END,
            o.created_at, coalesce(o.closed_at, o.created_at), CASE WHEN o.status = 'confirmed' THEN o.total_amount ELSE 0 END, e.event_id
        FROM retailflow.orders o
        LEFT JOIN retailflow.outbox_events e ON e.order_id = o.id AND e.store_id = o.store_id
            AND e.occurred_at = coalesce(o.closed_at, o.created_at)
            AND (CASE WHEN o.status = 'pending' THEN e.event_type IN ('order.reserved', 'order.created') ELSE e.event_type = 'order.' || o.status END);
        """;

    private const string Publish = """
        INSERT INTO retailflow.order_analytics AS a (order_id, store_id, status, created_at, state_changed_at, completed_sales_amount, last_event_id)
        SELECT order_id, store_id, status, created_at, state_changed_at, completed_sales_amount, last_event_id FROM pg_temp.analytics_rebuild_stage
        ON CONFLICT (order_id, store_id) DO UPDATE SET status = EXCLUDED.status, created_at = EXCLUDED.created_at,
            state_changed_at = EXCLUDED.state_changed_at, completed_sales_amount = EXCLUDED.completed_sales_amount, last_event_id = EXCLUDED.last_event_id
        WHERE (a.status, a.created_at, a.state_changed_at, a.completed_sales_amount, a.last_event_id)
            IS DISTINCT FROM (EXCLUDED.status, EXCLUDED.created_at, EXCLUDED.state_changed_at, EXCLUDED.completed_sales_amount, EXCLUDED.last_event_id);
        DELETE FROM retailflow.order_analytics a WHERE NOT EXISTS (
            SELECT 1 FROM pg_temp.analytics_rebuild_stage s WHERE s.order_id = a.order_id AND s.store_id = a.store_id);
        """;

    private static readonly string Checks = $$"""
        WITH items AS (
            SELECT i.order_id, i.store_id, sum(i.quantity * i.unit_price) AS total
            FROM retailflow.order_items i GROUP BY i.order_id, i.store_id
        ), expected_holds AS (
            SELECT i.store_id, i.product_id, sum(i.quantity) AS reserved
            FROM retailflow.order_items i JOIN retailflow.orders o ON o.id = i.order_id AND o.store_id = i.store_id
            WHERE o.status = 'pending'
            GROUP BY i.store_id, i.product_id
        ), terminal_movements AS (
            SELECT o.status, i.quantity, o.closed_at, i.order_id, i.store_id, m.kind, m.occurred_at,
                m.on_hand_before - m.on_hand_after AS on_hand_decrease, m.reserved_before - m.reserved_after AS reserved_decrease
            FROM retailflow.orders o JOIN retailflow.order_items i ON i.order_id = o.id AND i.store_id = o.store_id
            LEFT JOIN retailflow.inventory_movements m ON m.order_id = i.order_id AND m.store_id = i.store_id
                AND m.product_id = i.product_id AND m.kind IN ('confirm', 'release')
        ), missing_movements AS (
            SELECT EXISTS (SELECT 1 FROM retailflow.inventory_movements m
                WHERE m.order_id = t.order_id AND m.store_id = t.store_id) AS has_linked_history
            FROM terminal_movements t WHERE t.status <> 'pending' AND t.kind IS NULL
        )
        SELECT count(*), count(*) FILTER (WHERE s.status = 'confirmed'), coalesce(sum(s.completed_sales_amount), 0)::text,
            (SELECT count(*) FROM retailflow.inventory),
            (SELECT count(*) FROM retailflow.orders o FULL JOIN pg_temp.analytics_rebuild_stage staged ON staged.order_id = o.id AND staged.store_id = o.store_id
                LEFT JOIN items i ON i.order_id = o.id AND i.store_id = o.store_id
                WHERE o.id IS NULL OR staged.order_id IS NULL OR i.total IS DISTINCT FROM o.total_amount OR
                    (staged.status, staged.created_at, staged.state_changed_at, staged.completed_sales_amount)
                    IS DISTINCT FROM (CASE WHEN o.closed_at IS NULL THEN 'reserved' ELSE o.status END,
                        o.created_at, coalesce(o.closed_at, o.created_at), CASE WHEN o.status = 'confirmed' THEN i.total ELSE 0 END)),
            (SELECT count(*) FROM retailflow.inventory b FULL JOIN expected_holds h USING (store_id, product_id)
                WHERE b.store_id IS NULL OR b.reserved <> coalesce(h.reserved, 0) OR b.on_hand < b.reserved OR b.reserved < 0),
            (SELECT count(*) FROM retailflow.order_items i JOIN retailflow.orders o ON o.id = i.order_id AND o.store_id = i.store_id
                LEFT JOIN retailflow.stock_reservations r ON r.order_id = i.order_id AND r.store_id = i.store_id AND r.product_id = i.product_id
                WHERE o.status = 'pending' AND r.order_id IS NULL),
            (SELECT count(*) FROM terminal_movements WHERE kind IS NOT NULL AND
                (status = 'pending' OR occurred_at IS DISTINCT FROM closed_at OR reserved_decrease <> quantity OR
                    (kind, on_hand_decrease) IS DISTINCT FROM (
                        CASE WHEN status = 'confirmed' THEN 'confirm' ELSE 'release' END,
                        CASE WHEN status = 'confirmed' THEN quantity ELSE 0 END))),
            (SELECT count(*) FROM missing_movements WHERE has_linked_history),
            (SELECT count(*) FROM missing_movements WHERE NOT has_linked_history),
            count(*) FILTER (WHERE last_event_id IS NULL),
            ({{DifferenceCount}})
        FROM pg_temp.analytics_rebuild_stage s
        """;
}
