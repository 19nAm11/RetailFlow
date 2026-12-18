\set ON_ERROR_STOP on
\getenv demo_issuer RETAILFLOW_DEMO_ISSUER
\getenv admin_subject RETAILFLOW_DEMO_ADMIN_SUBJECT
\getenv manager_subject RETAILFLOW_DEMO_MANAGER_SUBJECT
\getenv associate_subject RETAILFLOW_DEMO_ASSOCIATE_SUBJECT
\getenv viewer_subject RETAILFLOW_DEMO_VIEWER_SUBJECT
\getenv disabled_subject RETAILFLOW_DEMO_DISABLED_SUBJECT

BEGIN;

\ir guard-dev-access.sql

CREATE TEMP TABLE demo_access_users (
    id uuid PRIMARY KEY,
    issuer varchar(512) COLLATE "C" NOT NULL,
    subject varchar(255) COLLATE "C" NOT NULL UNIQUE,
    is_admin boolean NOT NULL,
    is_disabled boolean NOT NULL
) ON COMMIT DROP;

INSERT INTO demo_access_users VALUES
    ('8e52c7d8-dae1-4f76-9ae3-48c6eb50b901', :'demo_issuer', :'admin_subject', true, false),
    ('8e52c7d8-dae1-4f76-9ae3-48c6eb50b902', :'demo_issuer', :'manager_subject', false, false),
    ('8e52c7d8-dae1-4f76-9ae3-48c6eb50b903', :'demo_issuer', :'associate_subject', false, false),
    ('8e52c7d8-dae1-4f76-9ae3-48c6eb50b904', :'demo_issuer', :'viewer_subject', false, false),
    ('8e52c7d8-dae1-4f76-9ae3-48c6eb50b905', :'demo_issuer', :'disabled_subject', false, true);

CREATE TEMP TABLE demo_access_stores (
    id uuid PRIMARY KEY,
    code varchar(64) NOT NULL,
    name varchar(200) NOT NULL,
    is_active boolean NOT NULL
) ON COMMIT DROP;

INSERT INTO demo_access_stores VALUES
    ('3165fb9e-a50b-48b9-b840-3f278870ba01', 'DEMO-NORTH', 'Demo North', true),
    ('3165fb9e-a50b-48b9-b840-3f278870ba02', 'DEMO-SOUTH', 'Demo South', true),
    ('3165fb9e-a50b-48b9-b840-3f278870ba03', 'DEMO-CLOSED', 'Demo Closed', false);

INSERT INTO retailflow.users (id, identity_issuer, identity_subject, is_admin, created_at, disabled_at)
SELECT id, issuer, subject, is_admin, statement_timestamp(),
    CASE WHEN is_disabled THEN statement_timestamp() END
FROM demo_access_users ORDER BY id
ON CONFLICT DO NOTHING;

INSERT INTO retailflow.stores (id, code, name, city, region, country_code, is_active, created_at, updated_at)
SELECT id, code, name, 'Tampa', 'FL', 'US', is_active, statement_timestamp(), statement_timestamp()
FROM demo_access_stores ORDER BY id
ON CONFLICT DO NOTHING;

DO $seed$
BEGIN
    IF EXISTS (
        SELECT 1 FROM demo_access_users expected LEFT JOIN retailflow.users actual ON actual.id = expected.id
        WHERE (actual.identity_issuer, actual.identity_subject) IS DISTINCT FROM (expected.issuer, expected.subject)
    ) OR EXISTS (
        SELECT 1 FROM demo_access_stores expected LEFT JOIN retailflow.stores actual ON actual.id = expected.id
        WHERE actual.code IS DISTINCT FROM expected.code
    ) THEN
        RAISE EXCEPTION 'Development access fixtures conflict with existing identities or stores';
    END IF;
END;
$seed$;

INSERT INTO retailflow.store_memberships (user_id, store_id, role, granted_at, revoked_at)
VALUES
    ('8e52c7d8-dae1-4f76-9ae3-48c6eb50b902', '3165fb9e-a50b-48b9-b840-3f278870ba01', 'manager', statement_timestamp(), NULL),
    ('8e52c7d8-dae1-4f76-9ae3-48c6eb50b902', '3165fb9e-a50b-48b9-b840-3f278870ba03', 'manager', statement_timestamp(), NULL),
    ('8e52c7d8-dae1-4f76-9ae3-48c6eb50b903', '3165fb9e-a50b-48b9-b840-3f278870ba02', 'associate', statement_timestamp(), NULL),
    ('8e52c7d8-dae1-4f76-9ae3-48c6eb50b904', '3165fb9e-a50b-48b9-b840-3f278870ba01', 'viewer', statement_timestamp(), NULL),
    ('8e52c7d8-dae1-4f76-9ae3-48c6eb50b904', '3165fb9e-a50b-48b9-b840-3f278870ba02', 'viewer', statement_timestamp(), statement_timestamp()),
    ('8e52c7d8-dae1-4f76-9ae3-48c6eb50b905', '3165fb9e-a50b-48b9-b840-3f278870ba01', 'manager', statement_timestamp(), NULL)
ON CONFLICT (user_id, store_id) DO NOTHING;

COMMIT;
