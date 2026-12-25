# PostgreSQL monitoring and incident diagnostics

Run the [read-only snapshot](../scripts/postgres-operational-snapshot.sql) from a trusted operations host. RetailFlow's API and Worker use separate runtime logins, and migrations run under a separate migrator. Use a dedicated observer with `CONNECT` to the target database and `pg_read_all_stats` for session visibility. Grant schema `USAGE` and `SELECT` on `retailflow.__ef_migrations_history` only if the observer needs migration history. Keep the observer out of runtime and migrator roles. Even a statistics role can see sensitive query text through other clients, so restrict credentials and access to the monitoring network. The supplied queries omit SQL text, bind values, and business rows. [PostgreSQL predefined roles](https://www.postgresql.org/docs/current/predefined-roles.html) · [RetailFlow database roles](local-postgresql.md)

Set up `retailflow-monitor` as a libpq service for the observer using your approved credential source. Verify TLS and the server hostname for remote connections. Keep credentials out of command lines, output, and source control. From the repository root run the following with `psql` and a connection timeout of five seconds in the service configuration. Each snapshot uses a read-only transaction and bounds statement time and lock waits.

```powershell
psql -X -d 'service=retailflow-monitor' -f scripts/postgres-operational-snapshot.sql
psql -X -d 'service=retailflow-monitor' -v storage=1 -f scripts/postgres-operational-snapshot.sql
psql -X -d 'service=retailflow-monitor' -v migration_history=1 -f scripts/postgres-operational-snapshot.sql
psql -X -d 'service=retailflow-monitor' -v slow_queries=1 -f scripts/postgres-operational-snapshot.sql
```

Use one polling runner per cluster for connection counts and one per monitored database for activity. Start at 60-second intervals for connections and waits, hourly for database size, and five minutes for statement statistics if enabled. Check migration history during deployment. Prefer managed metrics for connection and disk capacity, which remain useful when the observer cannot connect. Treat snapshot errors, hidden session states, and missing samples as unavailable data. The snapshot emits point-in-time results for operator use. The collection schedule and notification rules belong to the deployment monitor.

## Signals and operator actions

These thresholds are starting points. Tune them with a baseline from representative traffic, deployment windows, and maintenance. Page for sustained service impact or imminent capacity exhaustion. Send earlier warnings to the owning team for investigation.

| Signal | Starting condition | Operator action |
| --- | --- | --- |
| Connection saturation | Warn at 80% ordinary connection capacity for 5 minutes. Page at 95% for 2 minutes if connection attempts or pool acquisition are failing. | Compare total client sessions with `max_connections` minus reserved slots. The snapshot is a cluster-wide estimate, including privileged client sessions. Check per-role or database limits and Npgsql pool waits separately. Compare API and Worker replica counts and pool configuration with the connection budget. Identify the source of churn or unexpected sessions before changing pool sizes. [PostgreSQL connection settings](https://www.postgresql.org/docs/current/runtime-config-connection.html) |
| Long transactions | Warn on a transaction older than 60 seconds or a session idle in transaction for 30 seconds in two successive samples. Page if a transaction is blocking order traffic for 2 minutes. | Use the activity query below to identify the owning process. Check request and Worker traces for the open transaction boundary. Persistent idle transactions can hold locks and delay cleanup. Coordinate with the owner before intervening. |
| Lock waits | Warn when the oldest lock wait exceeds 15 seconds in two successive samples. Page when critical traffic is blocked for 2 minutes and errors or latency are rising. | Find the blocking PID and check its role, transaction age, and deployment activity. Investigate conflicting DDL, inventory hot rows, or transactions that hold locks across slow work. Verify the queue drains and error rates recover. |
| Failed migrations | Notify the deployment owner and block rollout on a nonzero migration job exit or a missing expected migration ID after the job. Page when the failed rollout leaves live traffic unhealthy. | Inspect sanitized job logs and compare the full applied migration list with the intended release. Migration history shows applied work only. A missing row gives no failure reason and does not prove that every attempted operation rolled back. Confirm the target, privileges, locks, and schema state before approving a retry or repair. [Migration workflow](ef-core.md) |
| Storage growth | Warn below 20% usable free volume capacity for 30 minutes or when measured growth projects exhaustion within 72 hours. Page below 10% with continuing growth or projected exhaustion within 24 hours. | Compare hourly database size with filesystem or managed storage metrics, including WAL, temporary space, and replication retention. Check the largest relations when table or index growth is suspected. Confirm capacity changes and retention policy with the database owner. |
| Slow queries | Warn when a statement averages over 250 ms across at least 20 calls per five-minute interval for three consecutive intervals. Page when slow statements coincide with sustained order-processing latency or API errors. | Compare statement IDs by interval execution time and by calls. Check plans with plain `EXPLAIN` in a controlled environment and correlate regressions with locks, I/O, and releases. Use representative sanitized parameters. [RetailFlow load analysis](postgresql-load-analysis.md) |

## Read-only investigation

Run these queries interactively in the same observer session. The first lists the oldest transactions in the target database and identifies blockers for at most 20 recent lock-wait candidates ordered by transaction age. A blocker PID of `0` can indicate a prepared transaction. Use blocker lookups for investigation. They briefly acquire lock-manager shared-state access and add overhead when polled frequently. [PostgreSQL monitoring statistics](https://www.postgresql.org/docs/current/monitoring-stats.html) · [PostgreSQL session information functions](https://www.postgresql.org/docs/current/functions-info.html)

```sql
BEGIN READ ONLY;
SET LOCAL statement_timeout = '5s';
SET LOCAL lock_timeout = '500ms';
SET LOCAL idle_in_transaction_session_timeout = '10s';

WITH candidates AS MATERIALIZED (
    SELECT pid, usename, state, xact_start, wait_event_type, wait_event
    FROM pg_catalog.pg_stat_activity
    WHERE datname = current_database() AND pid <> pg_backend_pid()
      AND (xact_start IS NOT NULL OR wait_event_type = 'Lock')
    ORDER BY (wait_event_type IS DISTINCT FROM 'Lock'), xact_start NULLS LAST
    LIMIT 20
)
SELECT pid, usename, state, statement_timestamp() - xact_start AS transaction_age,
       wait_event_type, wait_event,
       CASE WHEN wait_event_type = 'Lock' THEN pg_catalog.pg_blocking_pids(pid) END AS blockers
FROM candidates;

-- Use when investigating relation growth. Size calls may touch many relations.
WITH sizes AS MATERIALIZED (
    SELECT relname, pg_catalog.pg_total_relation_size(relid) AS bytes
    FROM pg_catalog.pg_stat_user_tables WHERE schemaname = 'retailflow'
)
SELECT relname, bytes FROM sizes ORDER BY bytes DESC LIMIT 15;
COMMIT;
```

For slow-query alerts, use a restricted collector with `pg_stat_statements` already enabled and installed in the monitored database. Enabling it requires a reviewed server configuration and may require a restart. The script shows the top 20 by lifetime execution time for triage. For interval alerts, collect cumulative calls and execution time by database and query ID outside that top-20 cutoff. Divide the change in total execution time by the change in calls. Discard intervals spanning a reset, restart, or entry eviction. A statement mean does not indicate request p95. The snapshot and collector should leave statistics intact. [PostgreSQL statement statistics](https://www.postgresql.org/docs/current/pgstatstatements.html)

Alerts and diagnostics leave database state untouched. Session cancellation or termination, migration repair, storage cleanup, configuration changes, and failover require a reviewed operator decision with the affected service owner. Verify recovery from fresh samples and a representative application request before resolving an incident. [RetailFlow operational alerts](operational-alerts.md)
