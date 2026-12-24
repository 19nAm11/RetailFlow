-- Run as a trusted database operator on the dedicated RetailFlow database.
-- This deliberately changes ownership of existing RetailFlow schema objects only.
BEGIN;
DO $roles$
DECLARE
    name text;
    obj record;
BEGIN
    FOREACH name IN ARRAY ARRAY['retailflow_migrator', 'retailflow_api', 'retailflow_worker',
                               'retailflow_recovery', 'retailflow_rebuild']
    LOOP
        IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = name) THEN
            EXECUTE format('CREATE ROLE %I LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS NOINHERIT', name);
        END IF;
        IF EXISTS (SELECT 1 FROM pg_roles r WHERE r.rolname = name AND
            (r.rolsuper OR r.rolcreatedb OR r.rolcreaterole OR r.rolreplication OR r.rolbypassrls
             OR NOT r.rolcanlogin OR EXISTS (SELECT 1 FROM pg_auth_members m WHERE m.member = r.oid))) THEN
            RAISE EXCEPTION 'Unexpected privileges or memberships for %', name;
        END IF;
    END LOOP;
    EXECUTE format('REVOKE ALL ON DATABASE %I FROM PUBLIC, retailflow_migrator, retailflow_api, retailflow_worker, retailflow_recovery, retailflow_rebuild', current_database());
    EXECUTE format('GRANT CONNECT ON DATABASE %I TO retailflow_migrator, retailflow_api, retailflow_worker, retailflow_recovery, retailflow_rebuild', current_database());
    EXECUTE format('GRANT TEMPORARY ON DATABASE %I TO retailflow_rebuild', current_database());
    IF EXISTS (SELECT 1 FROM pg_database d JOIN pg_roles r ON r.oid = d.datdba
        WHERE d.datname = current_database() AND r.rolname IN
        ('retailflow_migrator','retailflow_api','retailflow_worker','retailflow_recovery','retailflow_rebuild')) THEN
        RAISE EXCEPTION 'Database ownership must remain with the operator';
    END IF;
    REVOKE CREATE ON SCHEMA public FROM PUBLIC, retailflow_migrator, retailflow_api, retailflow_worker, retailflow_recovery, retailflow_rebuild;
    CREATE SCHEMA IF NOT EXISTS retailflow AUTHORIZATION retailflow_migrator;
    ALTER SCHEMA retailflow OWNER TO retailflow_migrator;
    FOR obj IN
        SELECT c.relname, c.relkind FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE n.nspname = 'retailflow' AND c.relkind IN ('r','p','S','v','m')
        ORDER BY CASE WHEN c.relkind = 'S' THEN 1 ELSE 0 END
    LOOP
        EXECUTE format('ALTER %s retailflow.%I OWNER TO retailflow_migrator',
            CASE obj.relkind WHEN 'S' THEN 'SEQUENCE' WHEN 'v' THEN 'VIEW'
                 WHEN 'm' THEN 'MATERIALIZED VIEW' ELSE 'TABLE' END, obj.relname);
    END LOOP;
    FOR obj IN
        SELECT p.proname, pg_get_function_identity_arguments(p.oid) AS args, p.prokind
        FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'retailflow'
    LOOP
        EXECUTE format('ALTER %s retailflow.%I(%s) OWNER TO retailflow_migrator',
            CASE WHEN obj.prokind = 'p' THEN 'PROCEDURE' ELSE 'FUNCTION' END, obj.proname, obj.args);
    END LOOP;
END
$roles$;
REVOKE ALL ON SCHEMA retailflow FROM PUBLIC, retailflow_api, retailflow_worker, retailflow_recovery, retailflow_rebuild;
GRANT USAGE ON SCHEMA retailflow TO retailflow_api, retailflow_worker, retailflow_recovery, retailflow_rebuild;
ALTER DEFAULT PRIVILEGES FOR ROLE retailflow_migrator REVOKE EXECUTE ON FUNCTIONS FROM PUBLIC;
COMMIT;
