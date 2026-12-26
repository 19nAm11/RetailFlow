#requires -Version 7.3
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$name = 'retailflow-migration-test-' + [Guid]::NewGuid().ToString('N').Substring(0, 10)
$serverImage = 'postgres:18.7-alpine3.25@sha256:8b91ad9fee480dd9c050dd82285299bd6922db2a7cf19afb00fdb936ec561ce5'
$tempRoot = [IO.Path]::TrimEndingDirectorySeparator((Resolve-Path ([IO.Path]::GetTempPath())).Path)
$scratch = New-Item -ItemType Directory (Join-Path $tempRoot $name)
$context = Join-Path $scratch.FullName 'release'
$baseline = '20261220041740_AddPendingUserAccess'
$networkCreated = $false
$serverStarted = $false
$imageBuilt = $false
$previous = @{}
foreach ($key in 'POSTGRES_PASSWORD','PGPASSWORD','MIGRATION_TEST_PASSWORD','Database__ConnectionString') {
    $previous[$key] = [Environment]::GetEnvironmentVariable($key)
}

function Read-Database([string]$Query, [string]$Database = 'retailflow') {
    docker exec $name psql -XAt -U postgres -d $Database -v ON_ERROR_STOP=1 -c $Query
}

function Wait-For([string]$Description, [scriptblock]$Condition) {
    $deadline = [DateTime]::UtcNow.AddSeconds(35)
    do {
        if (& $Condition) { return }
        Start-Sleep -Milliseconds 300
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timed out waiting for $Description."
}

function Invoke-ReleaseMigration([string]$ExpectedFailure = '') {
    $PSNativeCommandUseErrorActionPreference = $false
    $output = docker run --rm --network $name --read-only --cap-drop ALL --security-opt no-new-privileges:true `
        --env PGPASSWORD --env PGHOST=postgres --env PGDATABASE=retailflow --env PGUSER=retailflow_migrator `
        --env PGCONNECT_TIMEOUT=5 --env PGSSLMODE=disable "${name}:candidate" 2>&1 | Out-String
    $result = $LASTEXITCODE
    if ($ExpectedFailure) {
        if ($result -ne 3 -or !$output.Contains($ExpectedFailure)) { throw "Expected guarded migration failure '$ExpectedFailure'. $output" }
    } elseif ($result -ne 0 -or $output -notmatch 'verified_migrations') {
        throw "Migration did not complete with verified history. $output"
    }
}

Push-Location (Resolve-Path "$PSScriptRoot/../..").Path
try {
    ./scripts/prepare-migration.ps1 -OutputDirectory $context
    $expected = (Get-Content (Join-Path $context 'release-manifest.sql') -Raw).Split("'")[1].Split(',')
    $baselineCount = [Array]::IndexOf($expected, $baseline) + 1
    if ($baselineCount -lt 1 -or $baselineCount -ge $expected.Count) { throw 'The staging baseline must precede the tested release.' }

    docker build -f deploy/azure/migration/Dockerfile -t "${name}:candidate" $context
    $imageBuilt = $true
    docker network create --internal $name | Out-Null
    $networkCreated = $true
    $env:POSTGRES_PASSWORD = [Guid]::NewGuid().ToString('N')
    $env:MIGRATION_TEST_PASSWORD = [Guid]::NewGuid().ToString('N')
    docker run --rm -d --name $name --network $name --network-alias postgres `
        --env POSTGRES_PASSWORD --env POSTGRES_DB=retailflow $serverImage | Out-Null
    $serverStarted = $true
    Wait-For 'PostgreSQL 18 startup' {
        $PSNativeCommandUseErrorActionPreference = $false
        docker exec $name pg_isready -q -h 127.0.0.1 -U postgres -d retailflow
        $LASTEXITCODE -eq 0
    }

    $env:Database__ConnectionString = 'Host=127.0.0.1;Port=1;Database=offline_migration_build;Username=offline'
    $oldSql = Join-Path $scratch.FullName 'baseline.sql'
    dotnet ef migrations script 0 $baseline --no-build --configuration Release --context RetailFlowDbContext `
        --project src/RetailFlow.Infrastructure --startup-project src/RetailFlow.Api --output $oldSql -- --environment Development
    docker cp $oldSql "${name}:/tmp/baseline.sql"
    docker cp scripts/database-roles.sql "${name}:/tmp/roles.sql"
    docker cp scripts/staging-rollback-history.sql "${name}:/tmp/rollback-history.sql"
    docker exec $name psql -Xqw -U postgres -d retailflow -v ON_ERROR_STOP=1 -f /tmp/roles.sql `
        -c 'SET ROLE retailflow_migrator' -f /tmp/baseline.sql
    @'
\getenv release_password MIGRATION_TEST_PASSWORD
ALTER ROLE retailflow_migrator PASSWORD :'release_password';
CREATE ROLE rollback_observer LOGIN;
GRANT CONNECT ON DATABASE retailflow TO rollback_observer;
GRANT USAGE ON SCHEMA retailflow TO rollback_observer;
GRANT SELECT ON retailflow.__ef_migrations_history TO rollback_observer;
INSERT INTO retailflow.stores (id, code, name, city, region, country_code, is_active, created_at, updated_at)
VALUES (gen_random_uuid(), 'STAGING', 'Release staging', 'Tampa', 'FL', 'US', true, now(), now());
'@ | docker exec -i --env MIGRATION_TEST_PASSWORD $name psql -Xqw -U postgres -d retailflow -v ON_ERROR_STOP=1
    $env:PGPASSWORD = $env:MIGRATION_TEST_PASSWORD

    docker exec $name pg_dump -U postgres --format custom --file /tmp/pre-release.dump retailflow
    docker exec $name createdb -U postgres --template template0 recovery_test
    docker exec $name pg_restore -U postgres --exit-on-error --single-transaction --no-owner --no-privileges `
        --dbname recovery_test /tmp/pre-release.dump
    if ((Read-Database 'SELECT count(*) FROM retailflow.__ef_migrations_history' 'recovery_test') -ne $baselineCount -or
        (Read-Database "SELECT name FROM retailflow.stores WHERE code = 'STAGING'" 'recovery_test') -cne 'Release staging') {
        throw 'The pre-release backup did not restore the expected state.'
    }

    docker exec -d --env PGAPPNAME=migration_lock_fixture $name psql -Xq -U postgres -d retailflow `
        -c 'SELECT pg_advisory_lock(1764036712, 182); SELECT pg_sleep(90)'
    Wait-For 'the competing migration lock' {
        (Read-Database "SELECT EXISTS(SELECT FROM pg_locks l JOIN pg_stat_activity a ON a.pid=l.pid WHERE a.application_name='migration_lock_fixture' AND l.locktype='advisory' AND l.granted)") -eq 't'
    }
    Invoke-ReleaseMigration 'A RetailFlow migration session is already running.'
    $PSNativeCommandUseErrorActionPreference = $false
    $rollbackBlocked = docker exec $name psql -X -qAtw -U rollback_observer -d retailflow -v ON_ERROR_STOP=1 `
        -f /tmp/rollback-history.sql 2>&1 | Out-String
    $rollbackExit = $LASTEXITCODE
    $PSNativeCommandUseErrorActionPreference = $true
    if ($rollbackExit -ne 3 -or !$rollbackBlocked.Contains('A RetailFlow migration holds the schema lock')) {
        throw "Expected rollback history read to refuse an active migration. $rollbackBlocked"
    }
    Read-Database "SELECT pg_terminate_backend(pid, 5000) FROM pg_stat_activity WHERE application_name = 'migration_lock_fixture'" | Out-Null

    docker exec -d --env PGAPPNAME=migration_ddl_fixture $name psql -Xq -U postgres -d retailflow `
        -c 'BEGIN; LOCK TABLE retailflow.outbox_events IN ACCESS SHARE MODE; SELECT pg_sleep(90); ROLLBACK'
    Wait-For 'the conflicting DDL lock' {
        (Read-Database "SELECT EXISTS(SELECT FROM pg_locks l JOIN pg_stat_activity a ON a.pid=l.pid WHERE a.application_name='migration_ddl_fixture' AND l.relation='retailflow.outbox_events'::regclass AND l.granted)") -eq 't'
    }
    Invoke-ReleaseMigration 'lock timeout'
    if ((Read-Database 'SELECT count(*) FROM retailflow.__ef_migrations_history') -ne $baselineCount) { throw 'Failed DDL changed migration history.' }
    Read-Database "SELECT pg_terminate_backend(pid, 5000) FROM pg_stat_activity WHERE application_name = 'migration_ddl_fixture'" | Out-Null

    Invoke-ReleaseMigration
    Invoke-ReleaseMigration
    $actual = @(docker exec $name psql -X -qAtw -U rollback_observer -d retailflow -v ON_ERROR_STOP=1 -f /tmp/rollback-history.sql)
    if (($expected -join ',') -cne ($actual -join ',') -or
        (Read-Database "SELECT name FROM retailflow.stores WHERE code = 'STAGING'") -cne 'Release staging' -or
        (Read-Database "SELECT has_table_privilege('retailflow_api','retailflow.orders','SELECT') AND NOT has_schema_privilege('retailflow_api','retailflow','CREATE')") -ne 't') {
        throw 'The upgrade or repeated run changed expected data, history, or privileges.'
    }

    Read-Database "INSERT INTO retailflow.__ef_migrations_history VALUES ('20990101000000_FutureFixture', '10.0.16')" | Out-Null
    Invoke-ReleaseMigration 'Applied migrations are not a prefix of this release.'
    'PostgreSQL 18 staging rehearsal passed: backup restore, competing runner, DDL timeout, upgrade, repeat, runtime grants, and future history rejection.'
    'Rollback observer passed: refuses an active migration lock and reports the exact ordered history with restricted grants.'
    "Verified migration count: $($expected.Count)."
} finally {
    try {
        if ($serverStarted) { docker stop $name | Out-Null }
        if ($networkCreated) { docker network rm $name | Out-Null }
        if ($imageBuilt) { docker image rm "${name}:candidate" | Out-Null }
    } finally {
        foreach ($key in $previous.Keys) { [Environment]::SetEnvironmentVariable($key, $previous[$key]) }
        $resolved = (Resolve-Path -LiteralPath $scratch.FullName).Path
        if ($resolved -eq $scratch.FullName -and (Split-Path -Parent $resolved) -eq $tempRoot) { Remove-Item -LiteralPath $resolved -Recurse -Force }
        Pop-Location
    }
}
