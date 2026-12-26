SET search_path TO pg_catalog, pg_temp;
SET lock_timeout = '5s';
SET statement_timeout = '120s';
SET idle_in_transaction_session_timeout = '30s';

DO $$
BEGIN
    IF current_database() <> 'retailflow' OR session_user <> 'retailflow_migrator' THEN
        RAISE EXCEPTION 'Migration requires the retailflow database and the retailflow_migrator login.';
    END IF;
    -- Keep this key stable across releases. The one psql session owns it through final verification.
    IF NOT pg_try_advisory_lock(1764036712, 182) THEN
        RAISE EXCEPTION 'A RetailFlow migration session is already running.';
    END IF;
END $$;

DO $$
DECLARE
    release_ids text[] := string_to_array(current_setting('retailflow.release_migrations'), ',');
BEGIN
    IF cardinality(release_ids) = 0 OR
        EXISTS (SELECT FROM unnest(release_ids) AS ids(id) WHERE id !~ '^[0-9]{14}_[A-Za-z0-9_]+$') OR
        cardinality(release_ids) <> (SELECT count(DISTINCT id) FROM unnest(release_ids) AS ids(id)) THEN
        RAISE EXCEPTION 'The release migration manifest is invalid.';
    END IF;
    IF NOT EXISTS (SELECT FROM pg_namespace WHERE nspname = 'retailflow' AND nspowner = (SELECT oid FROM pg_roles WHERE rolname = session_user)) THEN
        RAISE EXCEPTION 'Run reviewed role and schema provisioning before migration.';
    END IF;
    IF to_regclass('retailflow.__ef_migrations_history') IS NULL THEN
        IF EXISTS (SELECT FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'retailflow') THEN
            RAISE EXCEPTION 'The RetailFlow schema contains objects without EF migration history.';
        END IF;
        RETURN;
    END IF;
    IF EXISTS (
        SELECT FROM retailflow.__ef_migrations_history AS applied
        FULL JOIN (
            SELECT id FROM unnest(release_ids) AS ids(id) ORDER BY id COLLATE "C"
            LIMIT (SELECT count(*) FROM retailflow.__ef_migrations_history)
        ) AS expected ON applied."MigrationId" = expected.id
        WHERE applied."MigrationId" IS NULL OR expected.id IS NULL
    ) THEN
        RAISE EXCEPTION 'Applied migrations are not a prefix of this release. Review the release and database history.';
    END IF;
END $$;
