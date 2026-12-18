DO $access_guard$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_catalog.pg_database
        WHERE datname = pg_catalog.current_database()
            AND pg_catalog.shobj_description(oid, 'pg_database') = 'RetailFlow disposable development access v1'
    ) THEN
        RAISE EXCEPTION 'Access seed requires a database marked for disposable RetailFlow development access'
            USING ERRCODE = '23514';
    END IF;
END;
$access_guard$;
