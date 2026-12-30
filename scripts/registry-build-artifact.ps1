#requires -Version 7.3
[CmdletBinding(DefaultParameterSetName='Export')]
param(
    [Parameter(Mandatory, ParameterSetName='Export')][switch]$Export,
    [Parameter(Mandatory, ParameterSetName='Import')][switch]$Import,
    [Parameter(Mandatory)][ValidateSet('backend','database-init')][string]$Component,
    [Parameter(Mandatory)][string]$Directory,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$Revision,
    [Parameter(Mandatory, ParameterSetName='Export')][string]$ScanDirectory,
    [Parameter(Mandatory, ParameterSetName='Import')][ValidatePattern('^[0-9a-f]{64}$')][string]$ManifestDigest
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$names = if ($Component -eq 'backend') { 'api','worker' } else { 'db-init' }
$images = @($names | ForEach-Object { "retailflow-${_}:candidate" })
$reports = @($names | ForEach-Object { "$_.json" }) + 'scanner.txt'
if ($Component -eq 'database-init') { $reports += 'review.sha256' }
$files = @('images.tar') + $reports
$manifestName = 'manifest.json'
$path = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Directory)
$manifestPath = Join-Path $path $manifestName
function Get-Sha256([string]$File) {
    (Get-FileHash -LiteralPath $File -Algorithm SHA256).Hash.ToLowerInvariant()
}

if ($Export) {
    if (Test-Path -LiteralPath $path) { throw 'Use a fresh publication artifact directory.' }
    $null = New-Item -ItemType Directory -Path $path
    foreach ($file in $reports) {
        Copy-Item -LiteralPath (Join-Path $ScanDirectory $file) -Destination (Join-Path $path $file)
    }
    docker save --output (Join-Path $path 'images.tar') @images
    $checksums = [ordered]@{}
    foreach ($file in $files) { $checksums[$file] = Get-Sha256 (Join-Path $path $file) }
    [ordered]@{ revision=$Revision; component=$Component; sha256=$checksums } |
        ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $manifestPath
    Get-Sha256 $manifestPath
    return
}

# The expected digest comes from the successful build job in this run, not the downloaded archive.
$artifactFiles = @(Get-ChildItem -LiteralPath $path -Force)
if ((Compare-Object ($files + $manifestName) $artifactFiles.Name -CaseSensitive) -or
    ($artifactFiles | Where-Object { $_.PSIsContainer -or $_.LinkType }) -or
    (Get-Sha256 $manifestPath) -cne $ManifestDigest) {
    throw 'Publication artifact file set or manifest checksum mismatch.'
}
$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json -AsHashtable
if ($manifest.revision -cne $Revision -or $manifest.component -cne $Component -or
    $manifest.sha256 -isnot [System.Collections.IDictionary] -or
    (Compare-Object $files @($manifest.sha256.Keys) -CaseSensitive)) {
    throw 'Publication artifact revision, component or manifest file set mismatch.'
}
foreach ($file in $files) {
    if ((Get-Sha256 (Join-Path $path $file)) -cne $manifest.sha256[$file]) {
        throw "Publication artifact checksum mismatch for $file."
    }
}
docker load --input (Join-Path $path 'images.tar')
