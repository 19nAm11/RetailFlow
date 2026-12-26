BEGIN READ ONLY;
SET LOCAL statement_timeout = '5s';

-- This key coordinates with the staging migration runner.
SELECT pg_try_advisory_xact_lock(1764036712, 182) AS schema_available \gset
\if :schema_available
SELECT "MigrationId" FROM retailflow.__ef_migrations_history ORDER BY "MigrationId" COLLATE "C";
\else
DO $$ BEGIN RAISE EXCEPTION 'A RetailFlow migration holds the schema lock. Hold the application rollback.'; END $$;
\endif

COMMIT;
