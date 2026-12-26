DO $$
BEGIN
    IF EXISTS (
        SELECT FROM retailflow.__ef_migrations_history AS applied
        FULL JOIN unnest(string_to_array(current_setting('retailflow.release_migrations'), ',')) AS expected(id)
            ON applied."MigrationId" = expected.id
        WHERE applied."MigrationId" IS NULL OR expected.id IS NULL
    ) THEN
        RAISE EXCEPTION 'Applied migration history does not match the release manifest.';
    END IF;
END $$;
