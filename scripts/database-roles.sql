-- Run as a trusted database operator on the dedicated RetailFlow database.
-- This deliberately changes ownership of existing RetailFlow schema objects only.
BEGIN;
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL lock_timeout = '5s';
SET LOCAL statement_timeout = '90s';
SET LOCAL createrole_self_grant = '';
DO $roles$
DECLARE
    name text;
    obj record;
    operator_role name := current_user;
    migrator_oid oid;
    schema_owner oid;
    temporary_set boolean := false;
    temporary_create boolean := false;
BEGIN
    IF NOT pg_try_advisory_xact_lock(1764036712, 182) THEN
        RAISE EXCEPTION 'A RetailFlow initialization or migration session is already running.';
    END IF;
    IF NOT EXISTS (SELECT FROM pg_database WHERE datname = current_database()
                   AND pg_has_role(datdba, 'USAGE')) THEN
        RAISE EXCEPTION 'Database privilege management requires its owner.';
    END IF;
    FOREACH name IN ARRAY ARRAY['retailflow_migrator', 'retailflow_api', 'retailflow_worker',
                               'retailflow_recovery', 'retailflow_rebuild']
    LOOP
        IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = name) THEN
            EXECUTE format('CREATE ROLE %I LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS NOINHERIT', name);
        END IF;
        IF EXISTS (SELECT 1 FROM pg_roles r WHERE r.rolname = name AND
            (r.rolsuper OR r.rolcreatedb OR r.rolcreaterole OR r.rolreplication OR r.rolbypassrls
             OR r.rolinherit OR NOT r.rolcanlogin OR EXISTS (SELECT 1 FROM pg_auth_members m WHERE m.member = r.oid))) THEN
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
    IF EXISTS (SELECT FROM pg_namespace n, LATERAL aclexplode(coalesce(n.nspacl, acldefault('n', n.nspowner))) a
               WHERE n.nspname = 'public' AND a.grantee = 0 AND a.privilege_type = 'CREATE')
       OR EXISTS (SELECT FROM pg_roles WHERE rolname IN
           ('retailflow_migrator','retailflow_api','retailflow_worker','retailflow_recovery','retailflow_rebuild')
           AND has_schema_privilege(oid, 'public', 'CREATE')) THEN
        RAISE EXCEPTION 'Could not restrict CREATE on the public schema.';
    END IF;

    SELECT oid INTO STRICT migrator_oid FROM pg_roles WHERE rolname = 'retailflow_migrator';
    SELECT nspowner INTO schema_owner FROM pg_namespace WHERE nspname = 'retailflow';
    -- PostgreSQL 16+ gives a non-superuser role creator ADMIN without SET by default.
    -- Use a separate, transaction-scoped grant to the operator. Leave the creator's ADMIN grant intact.
    IF NOT pg_has_role(migrator_oid, 'SET') THEN
        EXECUTE format('GRANT retailflow_migrator TO %I WITH ADMIN FALSE, INHERIT FALSE, SET TRUE GRANTED BY %I',
                       operator_role, operator_role);
        temporary_set := true;
    END IF;

    IF schema_owner IS NULL THEN
        CREATE SCHEMA retailflow AUTHORIZATION retailflow_migrator;
    ELSIF schema_owner <> migrator_oid THEN
        -- Transfer objects while the operator still owns the schema.
        GRANT CREATE ON SCHEMA retailflow TO retailflow_migrator;
    END IF;
    FOR obj IN
        SELECT c.oid, c.relname, c.relkind FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE n.nspname = 'retailflow' AND c.relkind IN ('r','p','S','v','m')
        ORDER BY CASE WHEN c.relkind = 'S' THEN 1 ELSE 0 END
    LOOP
        -- Changing a table's owner can also transfer its owned sequences.
        CONTINUE WHEN (SELECT relowner FROM pg_class WHERE oid = obj.oid) = migrator_oid;
        EXECUTE format('ALTER %s retailflow.%I OWNER TO retailflow_migrator',
            CASE obj.relkind WHEN 'S' THEN 'SEQUENCE' WHEN 'v' THEN 'VIEW'
                 WHEN 'm' THEN 'MATERIALIZED VIEW' ELSE 'TABLE' END, obj.relname);
    END LOOP;
    FOR obj IN
        SELECT p.proname, pg_get_function_identity_arguments(p.oid) AS args, p.prokind
        FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
        WHERE n.nspname = 'retailflow' AND p.proowner <> migrator_oid
    LOOP
        EXECUTE format('ALTER %s retailflow.%I(%s) OWNER TO retailflow_migrator',
            CASE obj.prokind WHEN 'p' THEN 'PROCEDURE' WHEN 'a' THEN 'AGGREGATE' ELSE 'FUNCTION' END,
            obj.proname, obj.args);
    END LOOP;

    IF schema_owner IS NOT NULL AND schema_owner <> migrator_oid THEN
        -- ALTER SCHEMA OWNER also checks CREATE on the database for the new owner.
        IF NOT has_database_privilege('retailflow_migrator', current_database(), 'CREATE') THEN
            EXECUTE format('GRANT CREATE ON DATABASE %I TO retailflow_migrator', current_database());
            temporary_create := true;
        END IF;
        ALTER SCHEMA retailflow OWNER TO retailflow_migrator;
    END IF;

    SET LOCAL ROLE retailflow_migrator;
    REVOKE ALL ON SCHEMA retailflow FROM PUBLIC, retailflow_api, retailflow_worker, retailflow_recovery, retailflow_rebuild;
    GRANT USAGE ON SCHEMA retailflow TO retailflow_api, retailflow_worker, retailflow_recovery, retailflow_rebuild;
    ALTER DEFAULT PRIVILEGES REVOKE EXECUTE ON FUNCTIONS FROM PUBLIC;
    IF operator_role = session_user THEN
        RESET ROLE;
    ELSE
        EXECUTE format('SET LOCAL ROLE %I', operator_role);
    END IF;

    IF temporary_create THEN
        EXECUTE format('REVOKE CREATE ON DATABASE %I FROM retailflow_migrator', current_database());
    END IF;
    IF temporary_set THEN
        EXECUTE format('REVOKE retailflow_migrator FROM %I GRANTED BY %I', operator_role, operator_role);
    END IF;
    IF EXISTS (SELECT FROM pg_database d,
                   LATERAL aclexplode(coalesce(d.datacl, acldefault('d', d.datdba))) a
               WHERE d.datname = current_database() AND a.grantee = 0)
       OR EXISTS (SELECT FROM pg_roles WHERE rolname IN
           ('retailflow_migrator','retailflow_api','retailflow_worker','retailflow_recovery','retailflow_rebuild')
           AND (NOT has_database_privilege(oid, current_database(), 'CONNECT')
                OR has_database_privilege(oid, current_database(), 'CREATE')
                OR has_database_privilege(oid, current_database(), 'TEMP') <> (rolname = 'retailflow_rebuild'))) THEN
        RAISE EXCEPTION 'Could not apply the required database privileges.';
    END IF;
END
$roles$;
COMMIT;
