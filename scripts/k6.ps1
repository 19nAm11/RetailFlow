#requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('smoke', 'load', 'stress', 'soak', 'mixed', 'perf01')][string]$Profile = 'mixed',
    [ValidateRange(1,45)][int]$SoakMinutes = 30,
    [string]$K6 = 'k6',
    [switch]$DatabaseDiagnostics,
    [switch]$PrepareStatements
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if ($PrepareStatements -and !$DatabaseDiagnostics) {
    throw '-PrepareStatements requires -DatabaseDiagnostics.'
}
if ($env:RETAILFLOW_TEST_POSTGRES -or $env:RETAILFLOW_TEST_RABBITMQ) {
    throw 'Clear external test overrides. This suite requires local Docker.'
}
if ($PSBoundParameters.ContainsKey('SoakMinutes') -and $Profile -ne 'soak') {
    throw '-SoakMinutes applies only to the soak profile.'
}
$endpoint = if ($env:DOCKER_HOST) { $env:DOCKER_HOST } else { docker context inspect --format '{{.Endpoints.docker.Host}}' }
if ($endpoint -notmatch '^(unix:///|npipe:////\./pipe/)') {
    throw 'Load testing requires a local Docker socket or named pipe.'
}
$binary = (Get-Command $K6 -CommandType Application -ErrorAction Stop).Source
$version = & $binary version
if ($LASTEXITCODE -or $version -notmatch ' v1\.6\.1\b') { throw 'Install k6 v1.6.1 for comparable runs.' }
. "$PSScriptRoot/compose-images.ps1"
$images = Get-RetailFlowImages
$phase = $Profile.ToLowerInvariant()
$run = [guid]::NewGuid().ToString('N')
$output = New-Item -ItemType Directory -Path (Join-Path $root "TestResults/k6/$run")
Write-Host "Output: $($output.FullName)"
Push-Location $root
try {
    dotnet build tests/RetailFlow.IntegrationTests -c Release -p:RestoreLockedMode=true
    if ($LASTEXITCODE) { throw 'Could not build isolated test host.' }
    $metadata = [ordered]@{
        run = $run
        profile = $phase
        databaseDiagnostics = $DatabaseDiagnostics.IsPresent
        prepareStatements = $PrepareStatements.IsPresent
        resolverSha256 = (Get-FileHash 'src/RetailFlow.Infrastructure/Persistence/ApplicationAccessResolver.cs').Hash
        startedUtc = [DateTime]::UtcNow.ToString('O')
        revision = (git rev-parse HEAD)
        dirty = [bool](git status --porcelain)
        sdk = (dotnet --version)
        k6 = $version
        os = [System.Runtime.InteropServices.RuntimeInformation]::OSDescription
        apiReplicas = 1
        soakMinutes = if ($phase -eq 'soak') { $SoakMinutes } else { $null }
        runtimeAvailableBytes = [GC]::GetGCMemoryInfo().TotalAvailableMemoryBytes
        logicalProcessors = [Environment]::ProcessorCount
        docker = (docker info --format '{{.ServerVersion}} CPU={{.NCPU}} MemoryBytes={{.MemTotal}}')
        postgres = $images.postgres
        keycloak = $images.keycloak
        topology = 'Single local Release API over loopback HTTP, Docker PostgreSQL and Keycloak, no Worker, broker or Redis'
        workload = @{}
    }
    if ($IsWindows) {
        $metadata.cpu = (Get-CimInstance Win32_Processor | Select-Object Name,NumberOfCores,NumberOfLogicalProcessors)
        $metadata.physicalMemoryBytes = (Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory
    } elseif ($IsLinux) {
        $metadata.cpu = ((Get-Content /proc/cpuinfo | Select-String '^model name' | Select-Object -First 1) -split ':')[-1].Trim()
        $metadata.physicalMemoryBytes = [long]((Get-Content /proc/meminfo -First 1) -split '\s+')[1] * 1024
    }
    foreach ($path in @('tests/load/seed.sql','tests/load/baseline.js','tests/load/workload.mjs','scripts/k6.ps1',
        'tests/RetailFlow.IntegrationTests/K6Environment.cs','tests/RetailFlow.IntegrationTests/IsolatedApiEnvironment.cs',
        'tests/RetailFlow.IntegrationTests/PostgresLoadDiagnostics.cs')) {
        $metadata.workload[$path] = (Get-FileHash -LiteralPath $path).Hash
    }
    $metadata | ConvertTo-Json | Set-Content (Join-Path $output 'environment.json')
    Set-Location tests/RetailFlow.IntegrationTests/bin/Release/net10.0
    $mode = if ($PrepareStatements) { 'prepared' } elseif ($DatabaseDiagnostics) { 'diagnostics' } else { 'default' }
    dotnet RetailFlow.IntegrationTests.dll --k6 $phase $binary $root $output.FullName $SoakMinutes $mode |
        Where-Object { -not $_.StartsWith('{') }
    $exitCode = $LASTEXITCODE
    $report = Join-Path $output "$phase.json"
    if (Test-Path -LiteralPath $report) {
        $summary = Get-Content -Raw -LiteralPath $report | ConvertFrom-Json -AsHashtable
        Write-Host "Expected stock conflicts: $($summary.expectedStockConflicts). Unexpected conflicts: $($summary.unexpectedConflicts). Unexpected errors: $($summary.errors)."
        foreach ($entry in $summary.operations.GetEnumerator()) {
            $op = $entry.Value
            Write-Host ('{0,-10} {1} completed, {2:N2} req/s, {3} errors, p50/p95/p99 {4:N2}/{5:N2}/{6:N2} ms' -f
                $entry.Key, $op.completed, $op.requestsPerSecond, $op.errors,
                $op.clientMs['p(50)'], $op.clientMs['p(95)'], $op.clientMs['p(99)'])
        }
    }
    if ($exitCode -or !(Test-Path -LiteralPath $report)) { throw "Load run failed with exit $exitCode. See $($output.FullName)." }
    Write-Host 'PostgreSQL reconciliation passed.'
} finally {
    Pop-Location
}
