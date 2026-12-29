#requires -Version 7.3
param([Parameter(Mandatory)][string]$OutputDirectory)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$target = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if (Test-Path -LiteralPath $target) { throw 'Use a fresh initialization build context.' }
$null = New-Item -ItemType Directory -Path $target
foreach ($source in 'deploy/azure/database-init/Dockerfile', 'deploy/azure/database-init/entrypoint.sh',
    'deploy/azure/database-init/preflight.sql', 'scripts/database-roles.sql') {
    $file = Join-Path $root $source
    $destination = Join-Path $target (Split-Path -Leaf $file)
    # Normalize checkout line endings so Windows and Linux build the same input.
    [IO.File]::WriteAllText($destination, [IO.File]::ReadAllText($file).Replace("`r`n", "`n"))
}
Get-ChildItem -LiteralPath $target -File | Sort-Object Name | ForEach-Object {
    '{0}  {1}' -f (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name
} | Set-Content -LiteralPath (Join-Path $target 'review.sha256') -Encoding ascii
Get-Content -LiteralPath (Join-Path $target 'review.sha256')
