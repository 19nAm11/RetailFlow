#!/bin/sh
set -eu

if [ "$#" -ne 0 ]; then
    echo 'Database initialization accepts no arguments.' >&2
    exit 2
fi
if [ -z "${PGPASSWORD:-}" ]; then
    echo 'Missing database initialization credential.' >&2
    exit 2
fi
if [ -z "${PGHOST:-}" ] || [ "${PGPORT:-}" != 5432 ] ||
   [ "${PGDATABASE:-}" != retailflow ] || [ "${PGUSER:-}" != rf_pg_operator ] ||
   [ -n "${PGHOSTADDR:-}${PGSERVICE:-}${PGOPTIONS:-}" ]; then
    echo 'Invalid database initialization target.' >&2
    exit 2
fi
export PGSSLMODE=verify-full PGSSLROOTCERT=system PGGSSENCMODE=disable PGCONNECT_TIMEOUT=5

psql -X --no-psqlrc --no-password --quiet --set=ON_ERROR_STOP=1 --set=VERBOSITY=terse \
    --file=/database-init/preflight.sql --file=/database-init/database-roles.sql
echo 'RetailFlow role and schema provisioning committed.'
