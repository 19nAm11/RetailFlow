# Local PostgreSQL

Docker Compose runs `postgres:19.0-bookworm` and stores the cluster in the `postgres-data` named volume. It publishes TCP port `15432` on `127.0.0.1` by default. Run the commands below from the RetailFlow repository root in PowerShell 7.3 or newer with Docker Desktop running Linux containers. [PostgreSQL Docker image documentation](https://hub.docker.com/_/postgres)

## Start and inspect

```powershell
if (-not (Test-Path -LiteralPath .env)) { Copy-Item .env.example .env }
```

Set `POSTGRES_PASSWORD` in the ignored `.env` file to a unique local development password. A generated hexadecimal password works without escaping in either `.env` or the .NET connection string. `POSTGRES_DB` and `POSTGRES_USER` both default to `retailflow`. If a process already uses port `15432`, set `POSTGRES_PORT` to another free host port. Use the same values in the connection string and checks below. Shell environment variables take precedence over `.env`. [Docker Compose environment variable precedence](https://docs.docker.com/compose/how-tos/environment-variables/variable-interpolation/)

```powershell
docker compose -p retailflow-local config --quiet
docker compose -p retailflow-local up --detach --wait --wait-timeout 90 postgres
docker compose -p retailflow-local ps postgres
docker compose -p retailflow-local port postgres 5432
docker compose -p retailflow-local logs --tail 50 postgres
```

`config --quiet` validates the Compose file without printing interpolated credentials. The health check polls PostgreSQL over TCP. PostgreSQL applies the initial database, role, and password settings when the named volume is empty. Editing `.env` after initialization leaves the stored credentials in place.

## Verify the connection

Run these read-only queries over TCP from inside the container. The password comes from the container environment and stays out of the command arguments. Expect `connection_ok` to be `1` and `application_tables` to be `0` on a fresh database.

```powershell
$queries = @(
    '--command=SELECT current_database(), current_user, 1 AS connection_ok;'
    "--command=SELECT count(*) AS application_tables FROM pg_catalog.pg_tables WHERE schemaname NOT IN ('pg_catalog', 'information_schema');"
)
docker compose -p retailflow-local exec -T postgres sh -ec 'export PGPASSWORD="$POSTGRES_PASSWORD"; exec psql -X -w -v ON_ERROR_STOP=1 -h 127.0.0.1 -p 5432 -U "$POSTGRES_USER" -d "$POSTGRES_DB" "$@"' sh @queries
```

With `psql` on your Windows `PATH`, also verify the host port the .NET applications use. Enter the same password at the prompt.

```powershell
psql -X -W -v ON_ERROR_STOP=1 -h 127.0.0.1 -p 15432 -U retailflow -d retailflow -c 'SELECT 1 AS connection_ok;'
```

## Configure the .NET API and Worker

Both hosts bind `Database:ConnectionString` to `DatabaseOptions`. For an API or Worker running from VS Code on Windows, use the published loopback port.

```text
Host=127.0.0.1;Port=15432;Database=retailflow;Username=retailflow;Password=<your local PostgreSQL password>
```

For a .NET host running on the same Compose network, use `Host=postgres;Port=5432` with the same database and credentials. Store the connection string in each project's [local .NET User Secrets](local-configuration.md#development-with-powershell-and-user-secrets) or supply `Database__ConnectionString` to the .NET process environment. Startup validates the connection string format. The `psql` checks verify the server connection before persistence and migrations are introduced. [Npgsql connection string parameters](https://www.npgsql.org/doc/connection-string-parameters.html)

## Create and seed the disposable demo

Start the local PostgreSQL service first. In the same PowerShell session, define the helper below to run `psql` inside the local Compose container. Create a separate database named `retailflow_demo` and mark it as disposable. The creation command stops if that name is already in use.

```powershell
function Invoke-RetailFlowDemoSql {
    $input | docker compose -p retailflow-local exec -T postgres sh -ec 'export PGPASSWORD="$POSTGRES_PASSWORD"; exec psql -X -w -v ON_ERROR_STOP=1 -h 127.0.0.1 -U "$POSTGRES_USER" "$@"' sh @args
    if ($LASTEXITCODE -ne 0) { throw 'Local demo SQL failed.' }
}

Invoke-RetailFlowDemoSql -d postgres `
    -c 'CREATE DATABASE retailflow_demo' `
    -c "COMMENT ON DATABASE retailflow_demo IS 'RetailFlow disposable development demo v1'"
```

Run the migrations from the repository root, then seed the marked database. Use your local PostgreSQL port and username if they differ from the defaults. The password prompt and connection-string builder keep credentials out of the script and command arguments.

```powershell
dotnet tool restore
if ($LASTEXITCODE -ne 0) { throw 'EF Core tool restore failed.' }

$demoConnection = [System.Data.Common.DbConnectionStringBuilder]::new()
$demoConnection['Host'] = '127.0.0.1'
$demoConnection['Port'] = 15432
$demoConnection['Database'] = 'retailflow_demo'
$demoConnection['Username'] = 'retailflow'
$demoConnection['Password'] = Read-Host 'Local PostgreSQL password' -MaskInput
$previousDatabaseConnection = $env:Database__ConnectionString
$env:Database__ConnectionString = $demoConnection.ConnectionString
try {
    dotnet ef database update --context RetailFlowDbContext --project src/RetailFlow.Infrastructure --startup-project src/RetailFlow.Api -- --environment Development
    if ($LASTEXITCODE -ne 0) { throw 'Demo migration failed.' }
} finally {
    $env:Database__ConnectionString = $previousDatabaseConnection
    $demoConnection.Clear()
}

Get-Content -LiteralPath scripts/seed-dev-data.sql -Raw | Invoke-RetailFlowDemoSql -d retailflow_demo
```

The seed requires the named database, its marker, and a local PostgreSQL connection. The first run locks and checks the application tables for existing rows before inserting anything. A successful rerun preserves edits to the existing demo data. The synthetic identity issuer is `https://retailflow-demo.invalid`. These identity records support database exercises and use fictional subjects. For access records backed by your development identity provider, use the [separate access seed](local-configuration.md#seed-development-access-records).

The seed creates three stores, including a disabled store, three products, four inventory balances, and five users with role and membership examples. The two example orders are confirmed and cancelled. Both have linked reservation, movement, event, and idempotency records. Demo outbox rows represent simulated past publications and are already marked published, so they stay out of dispatch.

### Reset the disposable demo only

Stop the API and Worker if they are connected to `retailflow_demo`. This reset deletes all rows in that marked database. It checks the marker and asks for the exact database name. PostgreSQL refuses the drop while other sessions remain connected. Run the migration and seed commands above again after recreating the database.

```powershell
$demoResetGuard = @'
DO $guard$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_database WHERE datname = 'retailflow_demo'
        AND shobj_description(oid, 'pg_database') = 'RetailFlow disposable development demo v1') THEN
        RAISE EXCEPTION 'The marked demo database was not found';
    END IF;
END;
$guard$;
'@

if ((Read-Host 'Type retailflow_demo to delete and recreate the demo database') -ceq 'retailflow_demo') {
    Invoke-RetailFlowDemoSql -d postgres `
        -c $demoResetGuard `
        -c 'DROP DATABASE retailflow_demo' `
        -c 'CREATE DATABASE retailflow_demo' `
        -c "COMMENT ON DATABASE retailflow_demo IS 'RetailFlow disposable development demo v1'"
}
```

## Back up

To back up a running database, write a custom-format archive, list its contents to check readability, and copy it to the ignored `backups/` directory. The dump contains the selected database. Keep it private. [PostgreSQL pg_dump documentation](https://www.postgresql.org/docs/19/app-pgdump.html)

```powershell
$backupName = "retailflow-$([guid]::NewGuid().ToString('N')).dump"
$containerBackup = "/tmp/$backupName"
$localBackup = Join-Path 'backups' $backupName
$partialBackup = "$localBackup.partial"
New-Item -ItemType Directory -Path backups -Force -ErrorAction Stop | Out-Null

try {
    docker compose -p retailflow-local exec -T postgres sh -ec 'umask 077; export PGPASSWORD="$POSTGRES_PASSWORD"; pg_dump -w -h 127.0.0.1 -p 5432 -U "$POSTGRES_USER" -d "$POSTGRES_DB" --format=custom --file="$1"; pg_restore --list "$1" > /dev/null' sh $containerBackup
    if ($LASTEXITCODE -ne 0) { throw 'PostgreSQL backup or archive check failed.' }

    docker compose -p retailflow-local cp "postgres:$containerBackup" $partialBackup
    if ($LASTEXITCODE -ne 0) { throw 'Could not copy the PostgreSQL archive.' }
    Move-Item -LiteralPath $partialBackup -Destination $localBackup -ErrorAction Stop
    Get-Item -LiteralPath $localBackup
} finally {
    if (Test-Path -LiteralPath $partialBackup) { Remove-Item -LiteralPath $partialBackup }
    docker compose -p retailflow-local exec -T postgres rm -f -- $containerBackup
}
```

## Shut down

Stop PostgreSQL and keep its container and named volume. Use the startup command to resume it.

```powershell
docker compose -p retailflow-local stop postgres
```

## Reset the local database

This reset permanently deletes the local PostgreSQL volume and every database it contains. Use the [database-specific reset](#reset-the-disposable-demo-only) for the demo alone. Stop the API and Worker first. Back up any data you need. These commands target the PostgreSQL volume for the `retailflow-local` project.

```powershell
docker volume inspect retailflow-local_postgres-data
if ($LASTEXITCODE -ne 0) { throw 'Could not inspect the local PostgreSQL volume.' }
if ((Read-Host 'Type RESET to delete the local PostgreSQL volume') -ceq 'RESET') {
    docker compose -p retailflow-local stop postgres
    if ($LASTEXITCODE -ne 0) { throw 'Could not stop PostgreSQL.' }
    docker compose -p retailflow-local rm -f postgres
    if ($LASTEXITCODE -ne 0) { throw 'Could not remove the PostgreSQL container.' }
    docker volume rm retailflow-local_postgres-data
    if ($LASTEXITCODE -ne 0) { throw 'Could not remove the local PostgreSQL volume.' }
    docker compose -p retailflow-local up --detach --wait --wait-timeout 90 postgres
}
```
