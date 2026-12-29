#requires -Version 7.3
param([string]$OpenSsl = 'openssl')

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$name = 'retailflow-init-' + [guid]::NewGuid().ToString('N').Substring(0, 12)
$results = New-Item -ItemType Directory -Force -Path "$root/TestResults/database-init/$name"
$context = Join-Path $results.FullName 'context'
$fixture = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) $name)
$initImage = "${name}:candidate"
$previous = @{}
foreach ($key in 'POSTGRES_PASSWORD','PGPASSWORD') { $previous[$key] = [Environment]::GetEnvironmentVariable($key) }
$server = $false
$network = $false

function Invoke-Provisioning([string]$DnsName, [string]$Expected = '', [switch]$WithoutSecret) {
    $run = @('--rm', '--network', $name, '--read-only', '--cap-drop=ALL', '--security-opt=no-new-privileges:true',
        '--env', "PGHOST=$DnsName", '--env', 'PGPORT=5432', '--env', 'PGDATABASE=retailflow',
        '--env', 'PGUSER=rf_pg_operator', '--env', 'SSL_CERT_FILE=/test-ca.pem',
        '--mount', "type=bind,source=$($fixture.FullName)/server.crt,target=/test-ca.pem,readonly")
    if (!$WithoutSecret) { $run += @('--env','PGPASSWORD') }
    $PSNativeCommandUseErrorActionPreference = $false
    $output = docker run @run $initImage 2>&1 | Out-String
    $exitCode = $LASTEXITCODE
    if ($output.Contains($env:PGPASSWORD) -or $output.Contains($env:POSTGRES_PASSWORD)) {
        throw 'Sensitive fixture material was detected in command output.'
    }
    if ($Expected) {
        if ($exitCode -eq 0 -or $output -notmatch $Expected -or $output -match 'provisioning committed') {
            throw "Expected a guarded failure matching $Expected. Exit code $exitCode. $output"
        }
    } elseif ($exitCode -ne 0 -or $output -notmatch 'provisioning committed') {
        throw "Unexpected initialization result. Exit code $exitCode. $output"
    }
}

function Invoke-FixtureSql([string]$Sql) {
    $Sql | docker exec -i --env PGPASSWORD $name psql -X -qAtw -U postgres -d retailflow -v ON_ERROR_STOP=1
}

try {
    & "$root/scripts/prepare-database-init.ps1" -OutputDirectory $context
    $files = Get-ChildItem -LiteralPath $context -File
    if (Compare-Object $files.Name @('Dockerfile','entrypoint.sh','preflight.sql','database-roles.sql','review.sha256')) {
        throw 'Unexpected build context files.'
    }
    $base = ((Get-Content -LiteralPath "$context/Dockerfile" | Where-Object { $_ -match '^FROM ' }) -split ' ')[1]
    docker build --platform linux/amd64 --iidfile "$($results.FullName)/image.id" -t $initImage $context
    if ((docker image inspect --format '{{.Config.User}}' $initImage) -cne '70:70' -or
        (docker run --rm --network none --entrypoint psql $initImage --version) -notmatch '^psql \(PostgreSQL\) 18\.') {
        throw 'Unexpected runtime user or PostgreSQL major.'
    }

    # A test-only certificate is created outside the build context. Only the ready fixture listens.
    & $OpenSsl req -x509 -nodes -newkey rsa:2048 -days 1 -subj '/CN=postgres' -addext 'subjectAltName=DNS:postgres' `
        -keyout "$($fixture.FullName)/server.key" -out "$($fixture.FullName)/server.crt" 2> "$($fixture.FullName)/openssl.log"
    if (!$IsWindows) { chmod 644 "$($fixture.FullName)/server.crt" }
    $env:POSTGRES_PASSWORD = [guid]::NewGuid().ToString('N')
    $env:PGPASSWORD = [guid]::NewGuid().ToString('N')
    docker network create --internal $name | Out-Null
    $network = $true
    $start = 'cp /fixture/server.key /tmp/server.key && chown postgres /tmp/server.key && chmod 600 /tmp/server.key && exec docker-entrypoint.sh postgres -c ssl=on -c ssl_cert_file=/fixture/server.crt -c ssl_key_file=/tmp/server.key'
    docker run -d --name $name --network $name --network-alias postgres --network-alias wrong-host `
        --env POSTGRES_PASSWORD --env POSTGRES_DB=retailflow --tmpfs /var/lib/postgresql `
        --mount "type=bind,source=$($fixture.FullName),target=/fixture,readonly" `
        --entrypoint /bin/sh $base -ec $start | Out-Null
    $server = $true
    docker exec $name sh -ec 'for i in $(seq 1 35); do pg_isready -q -U postgres -h 127.0.0.1 -d retailflow && exit 0; sleep 1; done; exit 1'
    Invoke-FixtureSql @'
\getenv operator_password PGPASSWORD
CREATE ROLE rf_pg_operator LOGIN CREATEROLE CREATEDB NOSUPERUSER NOREPLICATION NOBYPASSRLS PASSWORD :'operator_password';
ALTER DATABASE retailflow OWNER TO rf_pg_operator;
'@
    Invoke-Provisioning -DnsName postgres -Expected 'Missing database initialization credential' -WithoutSecret
    Invoke-Provisioning -DnsName wrong-host -Expected 'does not match host name'
    if ((Invoke-FixtureSql "SELECT count(*) FROM pg_roles WHERE rolname LIKE 'retailflow_%';") -ne '0') {
        throw 'A failed prerequisite changed the fixture.'
    }
    Invoke-Provisioning postgres
    Invoke-Provisioning postgres

    $operatorPassword = $env:PGPASSWORD
    try {
        $env:PGPASSWORD = [guid]::NewGuid().ToString('N')
        Invoke-Provisioning postgres 'password authentication failed'
    } finally { $env:PGPASSWORD = $operatorPassword }

    # Exercise transfer of an operator-owned schema, serial sequence, view and function.
    Invoke-FixtureSql @'
ALTER SCHEMA retailflow OWNER TO rf_pg_operator;
SET ROLE rf_pg_operator;
CREATE TABLE retailflow.legacy (id serial PRIMARY KEY);
INSERT INTO retailflow.legacy VALUES (17);
CREATE VIEW retailflow.legacy_view AS SELECT id FROM retailflow.legacy;
CREATE FUNCTION retailflow.legacy_function() RETURNS int LANGUAGE sql AS 'SELECT 1';
RESET ROLE;
'@
    Invoke-Provisioning postgres
    Invoke-Provisioning postgres

    Invoke-FixtureSql @'
DO $assert$
DECLARE
    subjects text[] := ARRAY['retailflow_migrator','retailflow_api','retailflow_worker','retailflow_recovery','retailflow_rebuild'];
BEGIN
    IF (SELECT count(*) FROM pg_roles WHERE rolname = ANY(subjects) AND rolcanlogin
          AND NOT (rolsuper OR rolcreaterole OR rolcreatedb OR rolreplication OR rolbypassrls OR rolinherit)) <> 5
       OR EXISTS (SELECT FROM pg_auth_members m JOIN pg_roles r ON r.oid = m.member WHERE r.rolname = ANY(subjects)) THEN
        RAISE EXCEPTION 'Unexpected role count or attributes.';
    END IF;
    IF pg_has_role('rf_pg_operator', 'retailflow_migrator', 'SET')
       OR EXISTS (SELECT FROM unnest(subjects) r WHERE
          NOT has_database_privilege(r, 'retailflow', 'CONNECT') OR has_database_privilege(r, 'retailflow', 'CREATE')
          OR has_database_privilege(r, 'retailflow', 'TEMP') <> (r = 'retailflow_rebuild')
          OR has_schema_privilege(r, 'public', 'CREATE')) THEN
        RAISE EXCEPTION 'Unexpected database permissions or surviving SET grant.';
    END IF;
    IF (SELECT nspowner::regrole::text FROM pg_namespace WHERE nspname='retailflow') <> 'retailflow_migrator'
       OR EXISTS (SELECT FROM pg_class WHERE relnamespace='retailflow'::regnamespace AND relowner <> 'retailflow_migrator'::regrole)
       OR EXISTS (SELECT FROM pg_proc WHERE pronamespace='retailflow'::regnamespace AND proowner <> 'retailflow_migrator'::regrole)
       OR has_schema_privilege('retailflow_api','retailflow','CREATE')
       OR NOT has_schema_privilege('retailflow_api','retailflow','USAGE')
       OR EXISTS (SELECT FROM pg_class WHERE relname='__ef_migrations_history') THEN
        RAISE EXCEPTION 'Unexpected ownership, grants or migrations.';
    END IF;
END
$assert$;
ALTER ROLE retailflow_worker CREATEROLE;
'@
    if ((Invoke-FixtureSql 'SELECT id FROM retailflow.legacy;') -ne '17') { throw 'Existing data changed during ownership transfer.' }
    Invoke-Provisioning postgres 'Unexpected privileges or memberships for retailflow_worker'
    # Also cover the existing local/superuser invocation without running migrations or runtime grants.
    Invoke-FixtureSql 'ALTER ROLE retailflow_worker NOCREATEROLE;'
    Invoke-FixtureSql (Get-Content -LiteralPath "$context/database-roles.sql" -Raw)
    'PostgreSQL 18 role initialization, repeat runs, ownership, missing credential, TLS and privilege rejection passed.' |
        Tee-Object -FilePath "$($results.FullName)/verification.log"
    'The unset-credential test simulates a missing secret at container entry. Azure secret resolution requires separate verification.'
} finally {
    foreach ($key in $previous.Keys) { [Environment]::SetEnvironmentVariable($key, $previous[$key]) }
    if ($server) { docker rm -f $name | Out-Null }
    if ($network) { docker network rm $name | Out-Null }
    foreach ($file in 'server.crt','server.key','openssl.log') {
        Remove-Item -LiteralPath (Join-Path $fixture.FullName $file) -ErrorAction SilentlyContinue
    }
    Remove-Item -LiteralPath $fixture.FullName
}
