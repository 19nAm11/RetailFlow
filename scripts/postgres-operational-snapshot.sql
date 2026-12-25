\set ON_ERROR_STOP on
\pset pager off

BEGIN READ ONLY;
SET LOCAL search_path = pg_catalog;
SET LOCAL statement_timeout = '5s';
SET LOCAL lock_timeout = '500ms';
SET LOCAL idle_in_transaction_session_timeout = '10s';

\echo Cluster connections (includes this monitoring session)
WITH limits AS (
    SELECT current_setting('max_connections')::integer AS maximum,
           current_setting('superuser_reserved_connections')::integer
               + current_setting('reserved_connections')::integer AS reserved
), usage AS (
    SELECT count(*) AS client_sessions
    FROM pg_stat_activity
    WHERE backend_type = 'client backend'
)
SELECT statement_timestamp() AS observed_at, maximum, reserved, client_sessions,
       greatest(maximum - reserved - client_sessions, 0) AS ordinary_slots_remaining,
       round(100.0 * client_sessions / nullif(maximum - reserved, 0), 1) AS ordinary_capacity_percent
FROM limits CROSS JOIN usage;

\echo Current database activity (excludes this monitoring session)
SELECT count(*) FILTER (WHERE state = 'active') AS active_sessions,
       count(*) FILTER (WHERE state LIKE 'idle in transaction%') AS idle_in_transaction_sessions,
       count(*) FILTER (WHERE state IS NULL) AS sessions_with_hidden_state,
       coalesce(max(extract(epoch FROM statement_timestamp() - xact_start)), 0) AS oldest_transaction_seconds,
       coalesce(max(extract(epoch FROM statement_timestamp() - state_change))
           FILTER (WHERE state LIKE 'idle in transaction%'), 0) AS longest_idle_in_transaction_seconds
FROM pg_stat_activity
WHERE datname = current_database() AND backend_type = 'client backend' AND pid <> pg_backend_pid();

\echo Current database lock waits
SELECT count(DISTINCT activity.pid) AS waiting_sessions,
       coalesce(max(extract(epoch FROM statement_timestamp() - locks.waitstart)), 0) AS oldest_lock_wait_seconds
FROM pg_stat_activity AS activity
JOIN pg_locks AS locks ON locks.pid = activity.pid AND NOT locks.granted
WHERE activity.datname = current_database() AND activity.pid <> pg_backend_pid();

\if :{?migration_history}
    \echo Applied migrations (empty history and inaccessible table are distinct)
    SELECT EXISTS (
        SELECT FROM pg_class AS relation
        JOIN pg_namespace AS ns ON ns.oid = relation.relnamespace
        WHERE ns.nspname = 'retailflow' AND relation.relname = '__ef_migrations_history'
          AND has_schema_privilege(ns.oid, 'USAGE') AND has_table_privilege(relation.oid, 'SELECT')
    ) AS can_read_history \gset
    \if :can_read_history
        SELECT "MigrationId" FROM retailflow.__ef_migrations_history ORDER BY "MigrationId";
    \else
        \echo Migration history unavailable. Check the target, table existence, and observer grants.
    \endif
\endif

\if :{?storage}
    \echo Current database size (bytes)
    SELECT statement_timestamp() AS observed_at, pg_database_size(current_database()) AS database_bytes;
\endif

\if :{?slow_queries}
    \echo Statements by cumulative execution time (current database, top-level, no SQL text)
    SELECT format($sql$
        SELECT statement_timestamp() AS observed_at, queryid, sum(calls) AS calls,
               round(sum(total_exec_time)::numeric, 2) AS total_exec_ms,
               round((sum(total_exec_time) / nullif(sum(calls), 0))::numeric, 2) AS mean_exec_ms
        FROM %I.pg_stat_statements
        WHERE dbid = (SELECT oid FROM pg_database WHERE datname = current_database()) AND toplevel
        GROUP BY queryid ORDER BY sum(total_exec_time) DESC, queryid LIMIT 20
    $sql$, ns.nspname)
    FROM pg_extension AS extension
    JOIN pg_namespace AS ns ON ns.oid = extension.extnamespace
    WHERE extension.extname = 'pg_stat_statements' \gexec
    SELECT CASE WHEN EXISTS (SELECT FROM pg_extension WHERE extname = 'pg_stat_statements')
           THEN 'Check the collector time window before interpreting cumulative totals.'
           ELSE 'pg_stat_statements is not installed in this database.' END AS statement_statistics_status;
\endif

COMMIT;
