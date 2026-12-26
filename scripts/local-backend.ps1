#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidateSet('Start', 'Verify', 'Status', 'Stop')] [string] $Action,
    [ValidatePattern('^retailflow-backend(?:-[a-z0-9]+)?$')] [string] $ProjectName = 'retailflow-backend',
    [ValidateRange(1024, 65535)] [int] $ApiPort = 5543,
    [switch] $Seed,
    [switch] $Redis,
    [switch] $Observability
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = (Resolve-Path "$PSScriptRoot/..").Path
$profileDirectory = [Environment]::GetFolderPath('LocalApplicationData')
if (!$profileDirectory) { throw 'A private per-user application data directory is required.' }
$stateDirectory = Join-Path $profileDirectory "RetailFlow/$ProjectName"
$envFile = Join-Path $stateDirectory 'backend.env'
$tlsPath = Join-Path $stateDirectory 'localhost.pfx'
$publicCert = Join-Path $stateDirectory 'localhost.pem'
$migrationPath = Join-Path $stateDirectory 'migrations.sql'
$configurationKeys = @('POSTGRES_PASSWORD', 'POSTGRES_API_PASSWORD', 'POSTGRES_WORKER_PASSWORD', 'POSTGRES_MIGRATOR_PASSWORD',
    'RABBITMQ_DEFAULT_PASS', 'RABBITMQ_WORKER_PASSWORD', 'RETAILFLOW_BACKEND_TLS_PASSWORD')

if ($Action -ne 'Start' -and ($Seed -or $Redis -or $Observability)) { throw 'Use feature switches with Start.' }
if ($Action -eq 'Start') {
    New-Item -ItemType Directory -Force -Path $stateDirectory | Out-Null
    if (!$IsWindows) { chmod 700 $stateDirectory }
    if (!(Test-Path -LiteralPath $envFile)) {
        $configurationKeys | ForEach-Object { "$_=$([Guid]::NewGuid().ToString('N'))" } |
            Set-Content -LiteralPath $envFile -Encoding ascii
    }
}
if (!(Test-Path -LiteralPath $envFile -PathType Leaf)) { throw 'Run Start for this Compose project first.' }
$settings = ConvertFrom-StringData (Get-Content -LiteralPath $envFile -Raw)
foreach ($key in $configurationKeys) {
    if ($settings[$key] -cnotmatch '^[0-9a-f]{32}$') { throw "Invalid local project setting $key." }
}

$overrides = @{
    RETAILFLOW_BACKEND_STATE = $stateDirectory.Replace('\', '/')
    RETAILFLOW_BACKEND_PORT = [string]$ApiPort
    RETAILFLOW_BACKEND_PROBE_NETWORK = '127.0.0.1/32'
    RETAILFLOW_BACKEND_CACHE = if ($Redis) { 'true' } else { 'false' }
    RETAILFLOW_BACKEND_TRACES = if ($Observability) { 'https://collector:4318/v1/traces' } else { '' }
    RETAILFLOW_BACKEND_METRICS = if ($Observability) { 'https://collector:4318/v1/metrics' } else { '' }
    RETAILFLOW_BACKEND_LOGS = if ($Observability) { 'https://collector:4318/v1/logs' } else { '' }
    RETAILFLOW_BACKEND_CA_FILE = if ($Observability) { '/run/retailflow/collector-ca.pem' } else { '/etc/ssl/certs/ca-certificates.crt' }
    Database__ConnectionString = 'Host=127.0.0.1;Port=1;Database=offline_migration_build;Username=offline'
}
foreach ($key in $configurationKeys) { $overrides[$key] = $settings[$key] }
$previous = @{}
foreach ($key in $overrides.Keys) {
    $previous[$key] = [Environment]::GetEnvironmentVariable($key)
    [Environment]::SetEnvironmentVariable($key, $overrides[$key])
}

$compose = @('compose', '--project-name', $ProjectName, '--env-file', $envFile,
    '-f', 'compose.yaml', '-f', 'compose.backend.yaml', '--profile', 'dev', '--profile', 'redis', '--profile', 'observability')

function Initialize-LocalCertificate([string]$Name, [string]$CertificatePath, [string]$KeyPath, [string]$Password) {
    if ((Test-Path -LiteralPath $KeyPath) -and (Test-Path -LiteralPath $CertificatePath)) {
        $existing = [Security.Cryptography.X509Certificates.X509Certificate2]::new($CertificatePath)
        try { if ($existing.NotAfter -gt (Get-Date).AddDays(1)) { return } }
        finally { $existing.Dispose() }
    }
    $key = [Security.Cryptography.RSA]::Create(2048)
    try {
        $hash = [Security.Cryptography.HashAlgorithmName]::SHA256
        $padding = [Security.Cryptography.RSASignaturePadding]::Pkcs1
        $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new("CN=$Name", $key, $hash, $padding)
        $names = [Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder]::new()
        $names.AddDnsName($Name)
        if ($Name -eq 'localhost') { $names.AddIpAddress([Net.IPAddress]::Loopback) }
        $request.CertificateExtensions.Add($names.Build())
        $certificate = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-1), [DateTimeOffset]::UtcNow.AddDays(30))
        try {
            if ($Password) {
                [IO.File]::WriteAllBytes($KeyPath, $certificate.Export([Security.Cryptography.X509Certificates.X509ContentType]::Pfx, $Password))
            } else {
                [IO.File]::WriteAllText($KeyPath, $key.ExportPkcs8PrivateKeyPem())
            }
            [IO.File]::WriteAllText($CertificatePath, $certificate.ExportCertificatePem())
        } finally { $certificate.Dispose() }
    } finally { $key.Dispose() }
    if (!$IsWindows) { chmod 644 $KeyPath $CertificatePath }
}

function Test-Backend {
    $port = docker @compose port api 8080
    $url = "https://$port"
    $nullDevice = if ($IsWindows) { 'NUL' } else { '/dev/null' }
    $probeOptions = @('--silent', '--noproxy', '*', '--max-time', '5', '--cacert', $publicCert,
        '--output', $nullDevice, '--write-out', '%{http_code}')
    $deadline = [DateTime]::UtcNow.AddSeconds(45)
    do {
        try { $ready = curl @probeOptions "$url/health/ready" }
        catch [System.Management.Automation.NativeCommandExitException] { $ready = 'unreachable' }
        $logs = (docker @compose logs --no-color --no-log-prefix --tail 100 worker) -join "`n"
        $queues = docker @compose exec -T rabbitmq rabbitmqctl -q list_queues -p retailflow name consumers
        $consumersReady = ($queues -match '^retailflow\.audit\.events\s+[1-9]\d*$') -and
            ($queues -match '^retailflow\.analytics\.orders\s+[1-9]\d*$')
        if ($ready -eq '200' -and $consumersReady -and $logs -match 'OutboxSample') { break }
        if ([DateTime]::UtcNow -ge $deadline) { throw "Backend readiness failed. API status $ready. Check API/Worker and dependency logs." }
        Start-Sleep -Seconds 1
    } while ($true)
    $live = curl @probeOptions --show-error "$url/health/live"
    $anonymous = curl @probeOptions --show-error "$url/api/v1/users/me"
    if ($live -ne '200' -or $anonymous -ne '401') { throw "Unexpected liveness or anonymous status ($live, $anonymous)." }
    "API $url — liveness 200, PostgreSQL readiness 200, protected request 401. Worker database sample and both RabbitMQ subscriptions verified."
}

Push-Location $root
try {
    switch ($Action) {
        'Stop' { docker @compose stop }
        'Status' { docker @compose ps --all }
        'Verify' { Test-Backend }
        'Start' {
            Initialize-LocalCertificate localhost $publicCert $tlsPath $settings.RETAILFLOW_BACKEND_TLS_PASSWORD
            Initialize-LocalCertificate collector (Join-Path $stateDirectory 'collector.pem') (Join-Path $stateDirectory 'collector.key')
            dotnet tool restore
            dotnet ef migrations script 0 --idempotent --context RetailFlowDbContext --configuration Release `
                --project src/RetailFlow.Infrastructure --startup-project src/RetailFlow.Api --output $migrationPath -- --environment Development
            if (!$IsWindows) { chmod 644 $migrationPath }

            $dependencies = @('postgres', 'rabbitmq')
            if ($Redis) { $dependencies += 'redis' }
            if ($Observability) { $dependencies += @('collector', 'dashboard') }
            docker @compose up -d --wait --wait-timeout 150 @dependencies
            $probeNetwork = docker network inspect --format '{{range .IPAM.Config}}{{println .Subnet}}{{end}}' "${ProjectName}_postgres-local" |
                Where-Object { $_ -match '^\d+\.\d+\.\d+\.\d+/\d+$' } | Select-Object -First 1
            if (!$probeNetwork) { throw 'The PostgreSQL bridge needs an IPv4 subnet for the loopback-published API probe.' }
            $env:RETAILFLOW_BACKEND_PROBE_NETWORK = $probeNetwork

            $permissions = (Get-Content config/rabbitmq/permissions.json -Raw | ConvertFrom-Json).worker
            docker @compose exec -T -e RABBITMQ_WORKER_PASSWORD rabbitmq sh -ec '
                if gosu rabbitmq rabbitmqctl -q list_users | cut -f1 | grep -qx retailflow_worker; then
                    gosu rabbitmq rabbitmqctl -q change_password retailflow_worker "$RABBITMQ_WORKER_PASSWORD"
                else
                    gosu rabbitmq rabbitmqctl -q add_user retailflow_worker "$RABBITMQ_WORKER_PASSWORD"
                fi
                gosu rabbitmq rabbitmqctl -q set_permissions -p retailflow retailflow_worker "$@"
            ' sh $permissions.configure $permissions.write $permissions.read | Out-Null

            if ($Seed) {
                docker @compose up -d database-init
                docker @compose wait database-init
                docker @compose exec -T postgres psql -Xq -U retailflow_local_operator -d retailflow_demo -v ON_ERROR_STOP=1 `
                    -c "COMMENT ON DATABASE retailflow_demo IS 'RetailFlow disposable development demo v1'"
                Get-Content scripts/seed-dev-data.sql -Raw | docker @compose exec -T postgres psql -Xq `
                    -U retailflow_local_operator -d retailflow_demo -v ON_ERROR_STOP=1
            }
            docker @compose up -d --build --wait --wait-timeout 150 api worker
            $disabled = @()
            if (!$Redis) { $disabled += 'redis' }
            if (!$Observability) { $disabled += @('collector', 'dashboard') }
            if ($disabled.Count) { docker @compose stop @disabled }
            Test-Backend
        }
    }
} finally {
    foreach ($key in $previous.Keys) { [Environment]::SetEnvironmentVariable($key, $previous[$key]) }
    Pop-Location
}
