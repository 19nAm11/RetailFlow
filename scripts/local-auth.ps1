#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Setup', 'Api', 'Worker', 'Web', 'Invite', 'Stop')]
    [string]$Action,
    [ValidatePattern('^invite-[a-z0-9]{3,24}$')]
    [string]$Username,
    [switch]$Observability
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Set-Location (Join-Path $PSScriptRoot '..')

if ($Observability) {
    if ($Action -notin 'Api', 'Worker') { throw 'Use -Observability only with Api or Worker.' }
    foreach ($signal in 'traces', 'metrics', 'logs') {
        $key = "OTEL_EXPORTER_OTLP_$($signal.ToUpperInvariant())_ENDPOINT"
        Set-Item -LiteralPath "Env:$key" -Value "http://127.0.0.1:4318/v1/$signal"
    }
    $env:OTEL_METRIC_EXPORT_INTERVAL = '5000'
}

$stateDirectory = & "$PSScriptRoot/local-secret-store.ps1"
$env:RETAILFLOW_LOCAL_AUTH_DIR = $stateDirectory.Replace('\', '/')
$settingsFile = Join-Path $stateDirectory '.env'
$browserSettings = 'frontend/.env.development.local'
$issuer = 'https://localhost:8443/realms/retailflow-dev'
$database = 'retailflow_access_demo'
$compose = @(
    'compose', '-p', 'retailflow-auth-local', '--env-file', $settingsFile,
    '-f', 'compose.yaml', '-f', 'compose.local-auth.yaml'
)

if ($Action -eq 'Setup') {
    $volumes = docker volume ls --filter 'label=com.docker.compose.project=retailflow-auth-local' --format '{{.Name}}'
    if ('retailflow-auth-local_postgres-data' -in $volumes -and
        'retailflow-auth-local_postgres-alpine-data' -notin $volumes) {
        throw 'An existing Bookworm database needs a logical migration before Setup. See docs/local-postgresql.md#migrate-an-existing-bookworm-volume.'
    }
    $tlsDirectory = New-Item -ItemType Directory -Force (Join-Path $stateDirectory 'tls')
    $mailLogin = Join-Path $stateDirectory 'mailpit-auth'
    if (-not (Test-Path -LiteralPath $mailLogin)) {
        Set-Content -LiteralPath $mailLogin -Encoding ascii -Value "local:$([guid]::NewGuid().ToString('N'))"
    }
    if (-not (Test-Path -LiteralPath $settingsFile)) {
        Set-Content -LiteralPath $settingsFile -Encoding ascii -Value @(
            "POSTGRES_DB=$database"
            "POSTGRES_PASSWORD=$([guid]::NewGuid().ToString('N'))"
            "KC_BOOTSTRAP_ADMIN_PASSWORD=$([guid]::NewGuid().ToString('N'))"
            "KC_HTTPS_KEY_STORE_PASSWORD=$([guid]::NewGuid().ToString('N'))"
            "RABBITMQ_DEFAULT_PASS=$([guid]::NewGuid().ToString('N'))"
        )
    }
    if (-not (Test-Path -LiteralPath $browserSettings)) {
        Copy-Item -LiteralPath 'frontend/.env.development.example' -Destination $browserSettings
    }
}

if (-not (Test-Path -LiteralPath $settingsFile)) {
    throw 'Run scripts/local-auth.ps1 Setup first.'
}

if ($Action -eq 'Stop') {
    docker @compose --profile dev stop
    return
}

if ($Action -eq 'Web') {
    if (-not (Test-Path -LiteralPath $browserSettings)) {
        throw 'Missing frontend/.env.development.local. Run Setup first.'
    }
    if (-not (Test-Path -LiteralPath 'frontend/node_modules/vite')) {
        npm --prefix frontend ci
    }
    npm --prefix frontend run dev
    return
}

$settings = ConvertFrom-StringData (Get-Content -LiteralPath $settingsFile -Raw)
if ($settings.POSTGRES_DB -cne $database) {
    throw 'The local auth setup only uses its dedicated RetailFlow access database.'
}
$runtimeKeys = @('POSTGRES_MIGRATOR_PASSWORD', 'POSTGRES_API_PASSWORD', 'POSTGRES_WORKER_PASSWORD',
    'RABBITMQ_WORKER_PASSWORD')
foreach ($key in $runtimeKeys) {
    if ($Action -eq 'Setup' -and !$settings[$key]) {
        $settings[$key] = [guid]::NewGuid().ToString('N')
        Add-Content -LiteralPath $settingsFile -Encoding ascii -Value "$key=$($settings[$key])"
    }
    if ($Action -in 'Setup', 'Api', 'Worker' -and $settings[$key] -cnotmatch '^[0-9a-f]{32}$') {
        throw 'Run Setup to provision the restricted local accounts.'
    }
}
$env:DOTNET_ENVIRONMENT = 'Development'
$databasePrefix = "Host=127.0.0.1;Port=15432;Database=$database"
$env:Authentication__Authority = $issuer
$env:Authentication__Audience = 'retailflow-api-local'
$env:Authentication__InvitationClientId = 'retailflow-web-local'
$env:Authentication__AdminMfaTimestampClaim = ''
$env:Authentication__AdminMfaAcr = 'urn:retailflow:acr:mfa'

if ($Action -in 'Api', 'Worker') {
    # Prevent bootstrap or maintenance credentials from leaking into the child host environment.
    foreach ($name in @('POSTGRES_PASSWORD', 'POSTGRES_MIGRATOR_PASSWORD', 'POSTGRES_API_PASSWORD',
            'POSTGRES_WORKER_PASSWORD', 'RABBITMQ_DEFAULT_PASS', 'RABBITMQ_WORKER_PASSWORD',
            'KC_BOOTSTRAP_ADMIN_PASSWORD', 'KC_HTTPS_KEY_STORE_PASSWORD', 'Messaging__ConnectionUri')) {
        Remove-Item "Env:$name" -ErrorAction SilentlyContinue
    }
}

switch ($Action) {
    'Invite' {
        if (-not $Username) { throw 'Provide -Username invite- followed by 3 to 24 letters or digits.' }
        & "$PSScriptRoot/local-invitations.ps1" -Username $Username
        return
    }
    'Api' {
        $env:Database__ConnectionString = "$databasePrefix;Username=retailflow_api;Password=$($settings.POSTGRES_API_PASSWORD)"
        dotnet run --project src/RetailFlow.Api/RetailFlow.Api.csproj --no-launch-profile -- --urls http://127.0.0.1:5080
        return
    }
    'Worker' {
        $env:Database__ConnectionString = "$databasePrefix;Username=retailflow_worker;Password=$($settings.POSTGRES_WORKER_PASSWORD)"
        $env:Messaging__ConnectionUri = "amqp://retailflow_worker:$($settings.RABBITMQ_WORKER_PASSWORD)@127.0.0.1:5672/retailflow"
        dotnet run --project src/RetailFlow.Worker/RetailFlow.Worker.csproj --no-launch-profile
        return
    }
}

dotnet dev-certs https --trust
dotnet dev-certs https --check --trust
dotnet dev-certs https --export-path (Join-Path $tlsDirectory.FullName 'localhost.pem') --format PEM --no-password
# Export in-process to keep the keystore password out of command-line arguments.
$certificate = [Security.Cryptography.X509Certificates.X509Certificate2]::CreateFromPemFile(
    (Join-Path $tlsDirectory.FullName 'localhost.pem'), (Join-Path $tlsDirectory.FullName 'localhost.key'))
try {
    [IO.File]::WriteAllBytes((Join-Path $tlsDirectory.FullName 'localhost.pfx'),
        $certificate.Export([Security.Cryptography.X509Certificates.X509ContentType]::Pfx, $settings.KC_HTTPS_KEY_STORE_PASSWORD))
} finally {
    $certificate.Dispose()
}

# Match the .NET hosts to the isolated Compose initialization, independent of other development shells.
foreach ($name in @('POSTGRES_DB', 'POSTGRES_USER', 'POSTGRES_PORT', 'POSTGRES_PASSWORD',
        'KC_HTTPS_KEY_STORE_PASSWORD', 'KC_BOOTSTRAP_ADMIN_PASSWORD',
        'RABBITMQ_DEFAULT_USER', 'RABBITMQ_DEFAULT_PASS', 'RABBITMQ_DEFAULT_VHOST',
        'RABBITMQ_AMQP_PORT', 'RABBITMQ_MANAGEMENT_PORT')) {
    Remove-Item "Env:$name" -ErrorAction SilentlyContinue
}
docker @compose --profile dev up -d --wait --wait-timeout 120 postgres keycloak rabbitmq mailpit

$metadata = $null
for ($attempt = 0; $attempt -lt 45; $attempt++) {
    try {
        $metadata = Invoke-RestMethod "$issuer/.well-known/openid-configuration" -TimeoutSec 3
        break
    } catch {
        Start-Sleep -Seconds 2
    }
}
if ($metadata.issuer -cne $issuer -or 'S256' -notin $metadata.code_challenge_methods_supported) {
    throw "Expected trusted Keycloak discovery and PKCE S256 at $issuer."
}

& "$PSScriptRoot/local-invitations.ps1"
$sqlCommand = 'export PGPASSWORD="$POSTGRES_PASSWORD"; exec psql -X -w -v ON_ERROR_STOP=1 -h 127.0.0.1 -U "$POSTGRES_USER" -d "$POSTGRES_DB" "$@"'
Get-Content scripts/database-roles.sql -Raw | docker @compose exec -T postgres sh -ec $sqlCommand
foreach ($entry in @(
        @('retailflow_migrator', 'POSTGRES_MIGRATOR_PASSWORD'),
        @('retailflow_api', 'POSTGRES_API_PASSWORD'),
        @('retailflow_worker', 'POSTGRES_WORKER_PASSWORD'))) {
    # Only generated hex credentials enter SQL, over stdin inside the local container.
    "ALTER ROLE $($entry[0]) PASSWORD '$($settings[$entry[1]])';" |
        docker @compose exec -T postgres sh -ec $sqlCommand | Out-Null
}
dotnet tool restore
$env:Database__ConnectionString = "$databasePrefix;Username=retailflow_migrator;Password=$($settings.POSTGRES_MIGRATOR_PASSWORD)"
try {
    dotnet ef database update --configuration Release --context RetailFlowDbContext --project src/RetailFlow.Infrastructure --startup-project src/RetailFlow.Api -- --environment Development
} finally {
    Remove-Item Env:Database__ConnectionString -ErrorAction SilentlyContinue
}
Get-Content scripts/database-runtime-grants.sql -Raw | docker @compose exec -T postgres sh -ec $sqlCommand

# The bootstrap account declares the topology in a separate, bounded command.
$env:Messaging__ConnectionUri = "amqp://retailflow_dev:$($settings.RABBITMQ_DEFAULT_PASS)@127.0.0.1:5672/retailflow"
try {
    dotnet run --configuration Release --project src/RetailFlow.Worker --no-launch-profile -- declare-topology
} finally {
    Remove-Item Env:Messaging__ConnectionUri -ErrorAction SilentlyContinue
}
$permissions = (Get-Content config/rabbitmq/permissions.json -Raw | ConvertFrom-Json).worker
$settings.RABBITMQ_WORKER_PASSWORD | docker @compose exec -T rabbitmq sh -ec '
    IFS= read -r password
    if gosu rabbitmq rabbitmqctl -q list_users | cut -f1 | grep -qx retailflow_worker; then
        gosu rabbitmq rabbitmqctl -q change_password retailflow_worker "$password"
    else
        gosu rabbitmq rabbitmqctl -q add_user retailflow_worker "$password"
    fi
    gosu rabbitmq rabbitmqctl -q set_user_tags retailflow_worker
    gosu rabbitmq rabbitmqctl -q set_permissions -p retailflow retailflow_worker "$@"
' sh $permissions.configure $permissions.write $permissions.read

$fixtureMarker = "COMMENT ON DATABASE $database IS 'RetailFlow disposable development access v1'"
docker @compose exec -T postgres sh -ec $sqlCommand sh -c $fixtureMarker

$realm = Get-Content config/keycloak/retailflow-dev-realm.json -Raw | ConvertFrom-Json
$fixtureEnvironment = @('--env', "RETAILFLOW_DEMO_ISSUER=$issuer")
foreach ($user in $realm.users) {
    $fixtureRole = $user.username.Substring('demo-'.Length).ToUpperInvariant()
    $fixtureEnvironment += @('--env', "RETAILFLOW_DEMO_${fixtureRole}_SUBJECT=$($user.id)")
}
$guard = Get-Content scripts/guard-dev-access.sql -Raw
$seed = (Get-Content scripts/seed-dev-access.sql -Raw).Replace('\ir guard-dev-access.sql', $guard)
$seed | docker @compose exec -T @fixtureEnvironment postgres sh -ec $sqlCommand

$loginFile = Join-Path $stateDirectory 'manager-login.txt'
if (-not (Test-Path -LiteralPath $loginFile)) {
    # The built-in master-realm CLI is used only here to set one local user's password.
    # The RetailFlow SPA remains a public Authorization Code + PKCE client.
    $admin = Invoke-RestMethod 'https://localhost:8443/realms/master/protocol/openid-connect/token' -Method Post -MaximumRedirection 0 -Body @{
        client_id = 'admin-cli'
        grant_type = 'password'
        username = 'retailflow-bootstrap'
        password = $settings.KC_BOOTSTRAP_ADMIN_PASSWORD
    }
    $manager = $realm.users | Where-Object username -eq 'demo-manager'
    $managerPassword = [guid]::NewGuid().ToString('N')
    $credential = @{ type = 'password'; value = $managerPassword; temporary = $false }
    Invoke-RestMethod "https://localhost:8443/admin/realms/retailflow-dev/users/$($manager.id)/reset-password" `
        -Method Put -Authentication Bearer -Token (ConvertTo-SecureString $admin.access_token -AsPlainText -Force) `
        -ContentType 'application/json' -Body ($credential | ConvertTo-Json -Compress)
    Set-Content -LiteralPath $loginFile -Encoding ascii -Value @('demo-manager', $managerPassword)
}

Write-Host 'Local manager credentials are in %LOCALAPPDATA%/RetailFlow/local-auth/manager-login.txt. Keep this file private.'
