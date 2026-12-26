#!/bin/sh
set -eu

export PGUSER=retailflow_local_operator PGPASSWORD="$POSTGRES_PASSWORD"
psql -Xqw -v ON_ERROR_STOP=1 -f /bootstrap/roles.sql
psql -Xqw -v ON_ERROR_STOP=1 <<'SQL'
\getenv api_password POSTGRES_API_PASSWORD
\getenv worker_password POSTGRES_WORKER_PASSWORD
\getenv migrator_password POSTGRES_MIGRATOR_PASSWORD
BEGIN;
ALTER ROLE retailflow_api PASSWORD :'api_password';
ALTER ROLE retailflow_worker PASSWORD :'worker_password';
ALTER ROLE retailflow_migrator PASSWORD :'migrator_password';
COMMIT;
SQL

export PGUSER=retailflow_migrator PGPASSWORD="$POSTGRES_MIGRATOR_PASSWORD"
psql -Xqw -v ON_ERROR_STOP=1 -f /bootstrap/migrations.sql -f /bootstrap/grants.sql
