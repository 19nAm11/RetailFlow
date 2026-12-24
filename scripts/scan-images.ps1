#requires -Version 7.3
param([string]$Trivy = 'trivy')
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/compose-images.ps1"
. "$PSScriptRoot/image-policy.ps1"
$root = Split-Path -Parent $PSScriptRoot
$directory = (New-Item -ItemType Directory "$root/TestResults/image-scans/$([guid]::NewGuid().ToString('N'))").FullName
Write-Host "Image reports in $directory"
$targets = foreach ($name in 'api','worker','frontend') {
    @{ name = $name; kind = 'runtime'; image = "retailflow-${name}:candidate" }
}
foreach ($folder in 'deploy','frontend') {
    $base = (Get-Content "$root/$folder/Dockerfile" | Where-Object { $_ -match '^FROM ' } | Select-Object -First 1).Split(' ')[1]
    $targets += @{ name = "$folder-base"; kind = 'base'; image = $base }
}
foreach ($pair in (Get-RetailFlowImages).GetEnumerator()) {
    $targets += @{ name = $pair.Key; kind = 'development'; image = $pair.Value }
}
$blocked = @()
foreach ($target in $targets) {
    $name = $target.name
    $image = $target.image
    if ($target.kind -ne 'runtime') {
        if ($image -cnotmatch '@sha256:[0-9a-f]{64}$') { throw "Unpinned $name" }
        docker pull --quiet $image | Out-Null
    } else {
        $user = docker image inspect --format '{{.Config.User}}' $image
        if ($user -notmatch '^[1-9][0-9]*:[1-9][0-9]*$') { throw "Expected numeric, non-root UID and GID for $name" }
    }
    $id = docker image inspect --format '{{.Id}}' $image
    # Keep full image configuration out of uploaded artifacts.
    $json = & $Trivy image --image-src docker --scanners vuln --timeout 5m --no-progress --format json $image
    $report = ($json -join "`n") | ConvertFrom-Json
    if ($report.Metadata.ImageID -ne $id) { throw "Scanned unexpected image for $name" }
    $result = Get-ImageAssessment $name $target.kind $report
    $result.reference = $image
    $result.scannedUtc = [datetime]::UtcNow.ToString('o')
    $result | ConvertTo-Json -Depth 6 | Set-Content "$directory/$name.json"
    $line = "$name ($($target.kind)) total=$($result.total) high/critical=$($result.highCritical) fixable high/critical=$($result.fixableHighCritical)"
    Write-Host $line
    if ($env:GITHUB_STEP_SUMMARY) { Add-Content $env:GITHUB_STEP_SUMMARY "- $line" }
    if ($result.blocked) { $blocked += $name }
    elseif ($result.highCritical) {
        if ($env:GITHUB_ACTIONS) { Write-Host "::warning::$line" } else { Write-Warning $line }
    }
}
& $Trivy --version | Tee-Object "$directory/scanner.txt"
if ($blocked.Count) { throw "Image policy failed for $($blocked -join ', ')" }
