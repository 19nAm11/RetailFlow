#requires -Version 7.3
param([string]$Trivy = 'trivy', [switch]$BackendOnly, [switch]$StagingRelease, [switch]$DatabaseInit, [string]$ReportDirectory,
    [ValidatePattern('^[a-z0-9][a-z0-9_.-]{0,127}$')][string]$LocalTag = 'candidate')
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/compose-images.ps1"
. "$PSScriptRoot/image-policy.ps1"
$root = Split-Path -Parent $PSScriptRoot
if ($DatabaseInit -and ($BackendOnly -or $StagingRelease)) { throw 'Select only the database initialization image.' }
if (!$ReportDirectory) { $ReportDirectory = "$root/TestResults/image-scans/$([guid]::NewGuid().ToString('N'))" }
$directory = (New-Item -ItemType Directory -Path $ReportDirectory).FullName
Write-Host "Image reports in $directory"
$runtimes = if ($DatabaseInit) { @('db-init') } else {
    @('api','worker')
    if ($StagingRelease) { 'migration'; 'staging-smoke' }
    if (!$BackendOnly) { 'frontend' }
}
$targets = foreach ($name in $runtimes) {
    @{ name = $name; kind = 'runtime'; image = "retailflow-${name}:$LocalTag" }
}
if (!$BackendOnly -and !$DatabaseInit) {
    foreach ($folder in 'deploy','frontend') {
        $base = (Get-Content "$root/$folder/Dockerfile" | Where-Object { $_ -match '^FROM ' } | Select-Object -First 1).Split(' ')[1]
        $targets += @{ name = "$folder-base"; kind = 'base'; image = $base }
    }
    $workerBase = (Get-Content "$root/deploy/worker/Dockerfile" | Where-Object { $_ -match '^FROM .* AS runtime$' }).Split(' ')[1]
    if ($workerBase -notin $targets.image) {
        $targets += @{ name = 'worker-base'; kind = 'base'; image = $workerBase }
    }
    foreach ($pair in (Get-RetailFlowImages).GetEnumerator()) {
        $targets += @{ name = $pair.Key; kind = 'development'; image = $pair.Value }
    }
    $collectorImage = 'retailflow-collector:candidate'
    docker build --tag $collectorImage "$root/deploy/observability"
    if ($LASTEXITCODE -ne 0) { throw 'Collector image build failed.' }
    $targets += @{ name = 'collector'; kind = 'development'; image = $collectorImage }
}
$blocked = @()
foreach ($target in $targets) {
    $name = $target.name
    $image = $target.image
    if ($target.kind -ne 'runtime' -and $name -ne 'collector') {
        if ($image -cnotmatch '@sha256:[0-9a-f]{64}$') { throw "Unpinned $name" }
        docker pull --quiet $image | Out-Null
    } else {
        $user = docker image inspect --format '{{.Config.User}}' $image
        if ($user -notmatch '^[1-9][0-9]*:[1-9][0-9]*$') { throw "Expected numeric, non-root UID and GID for $name" }
    }
    $id = docker image inspect --format '{{.Id}}' $image
    # Keep full image configuration out of uploaded artifacts.
    $inventory = @()
    if ($name -eq 'collector') { $inventory = @('--list-all-pkgs') }
    $scanners = if ($target.kind -eq 'runtime') { 'vuln,secret' } else { 'vuln' }
    $json = & $Trivy image --image-src docker --scanners $scanners --timeout 5m --no-progress --format json @inventory $image
    $report = ($json -join "`n") | ConvertFrom-Json
    if ($report.Metadata.ImageID -ne $id) { throw "Scanned unexpected image for $name" }
    if ($name -eq 'collector' -and !($report.Results | Where-Object {
        $_.Class -eq 'lang-pkgs' -and $_.Type -eq 'gobinary' -and $_.Target.TrimStart('/') -eq 'otelcol'
    })) {
        throw 'Missing Collector binary scan.'
    }
    $result = Get-ImageAssessment $name $target.kind $report
    $result.reference = $image
    $result.imageId = $id
    $result.scannedUtc = [datetime]::UtcNow.ToString('o')
    $result | ConvertTo-Json -Depth 6 | Set-Content "$directory/$name.json"
    $line = "$name ($($target.kind)) total=$($result.total) high/critical=$($result.highCritical) fixable high/critical=$($result.fixableHighCritical) secret matches=$($result.secretMatches)"
    Write-Host $line
    if ($env:GITHUB_STEP_SUMMARY) { Add-Content $env:GITHUB_STEP_SUMMARY "- $line" }
    if ($result.blocked) { $blocked += $name }
    elseif ($result.highCritical) {
        if ($env:GITHUB_ACTIONS) { Write-Host "::warning::$line" } else { Write-Warning $line }
    }
}
& $Trivy --version | Tee-Object "$directory/scanner.txt"
if ($blocked.Count) { throw "Image policy failed for $($blocked -join ', ')" }
