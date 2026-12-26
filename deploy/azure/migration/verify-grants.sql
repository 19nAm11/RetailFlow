DO $$
BEGIN
    IF NOT has_table_privilege('retailflow_api', 'retailflow.orders', 'SELECT') OR
        NOT has_table_privilege('retailflow_worker', 'retailflow.outbox_events', 'SELECT') OR
        has_table_privilege('retailflow_api', 'retailflow.__ef_migrations_history', 'UPDATE') OR
        has_table_privilege('retailflow_worker', 'retailflow.__ef_migrations_history', 'UPDATE') OR
        has_schema_privilege('retailflow_api', 'retailflow', 'CREATE') OR
        has_schema_privilege('retailflow_worker', 'retailflow', 'CREATE') THEN
        RAISE EXCEPTION 'Runtime migration privilege verification failed.';
    END IF;
END $$;

SELECT count(*) AS verified_migrations, max(id COLLATE "C") AS release_migration
FROM unnest(string_to_array(current_setting('retailflow.release_migrations'), ',')) AS expected(id);
