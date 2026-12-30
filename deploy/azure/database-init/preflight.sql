DO $preflight$
BEGIN
    IF current_database() <> 'retailflow' OR session_user <> 'rf_pg_operator' OR
       current_setting('server_version_num')::int NOT BETWEEN 180000 AND 189999 OR
       NOT EXISTS (SELECT FROM pg_stat_ssl WHERE pid = pg_backend_pid() AND ssl) THEN
        RAISE EXCEPTION 'Initialization requires PostgreSQL 18, TLS and the approved RetailFlow administrator.';
    END IF;
END
$preflight$;
