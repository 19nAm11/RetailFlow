#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Setup', 'Api', 'Worker', 'Web', 'Invite')]
    [string]$Action,
    [ValidatePattern('^invite-[a-z0-9]{3,24}$')]
    [string]$Username
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Set-Location (Join-Path $PSScriptRoot '..')

$stateDirectory = 'secrets/local-auth'
$settingsFile = Join-Path $stateDirectory '.env'
$browserSettings = 'frontend/.env.development.local'
$issuer = 'https://localhost:8443/realms/retailflow-dev'
$database = 'retailflow_access_demo'
$compose = @(
    'compose', '-p', 'retailflow-auth-local', '--env-file', $settingsFile,
    '-f', 'compose.yaml', '-f', 'compose.local-auth.yaml'
)

if ($Action -eq 'Setup') {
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
$env:DOTNET_ENVIRONMENT = 'Development'
$env:Database__ConnectionString = "Host=127.0.0.1;Port=15432;Database=$database;Username=retailflow;Password=$($settings.POSTGRES_PASSWORD)"
$env:Authentication__Authority = $issuer
$env:Authentication__Audience = 'retailflow-api-local'
$env:Authentication__InvitationClientId = 'retailflow-web-local'
$env:Authentication__AdminMfaTimestampClaim = ''
$env:Authentication__AdminMfaAcr = 'urn:retailflow:acr:mfa'

switch ($Action) {
    'Invite' {
        if (-not $Username) { throw 'Provide -Username invite- followed by 3 to 24 letters or digits.' }
        & "$PSScriptRoot/local-invitations.ps1" -Username $Username
        return
    }
    'Api' {
        dotnet run --project src/RetailFlow.Api/RetailFlow.Api.csproj --no-launch-profile -- --urls http://127.0.0.1:5080
        return
    }
    'Worker' {
        $env:Messaging__ConnectionUri = "amqp://retailflow_dev:$($settings.RABBITMQ_DEFAULT_PASS)@127.0.0.1:5672/retailflow"
        dotnet run --project src/RetailFlow.Worker/RetailFlow.Worker.csproj --no-launch-profile
        return
    }
}

dotnet dev-certs https --trust
dotnet dev-certs https --check --trust
dotnet dev-certs https --export-path (Join-Path $tlsDirectory.FullName 'localhost.pfx') --password $settings.KC_HTTPS_KEY_STORE_PASSWORD
dotnet dev-certs https --export-path (Join-Path $tlsDirectory.FullName 'localhost.pem') --format PEM --no-password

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
dotnet tool restore
dotnet ef database update --configuration Release --context RetailFlowDbContext --project src/RetailFlow.Infrastructure --startup-project src/RetailFlow.Api -- --environment Development

$sqlCommand = 'export PGPASSWORD="$POSTGRES_PASSWORD"; exec psql -X -w -v ON_ERROR_STOP=1 -h 127.0.0.1 -U "$POSTGRES_USER" -d "$POSTGRES_DB" "$@"'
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

Write-Host "Local manager credentials are in $loginFile. Keep this ignored file private."
