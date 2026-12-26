#requires -Version 7.3
[CmdletBinding()]
param([Parameter(Mandatory)][string]$OutputDirectory)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$target = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if (Test-Path -LiteralPath $target) { throw 'Use a new output directory for each migration release.' }
$root = Split-Path -Parent $PSScriptRoot
$previous = $env:Database__ConnectionString
Push-Location $root
try {
    # The design-time factory needs valid syntax. These commands do not connect.
    $env:Database__ConnectionString = 'Host=127.0.0.1;Port=1;Database=offline_migration_build;Username=offline'
    $projectOptions = @('--configuration', 'Release', '--context', 'RetailFlowDbContext',
        '--project', 'src/RetailFlow.Infrastructure', '--startup-project', 'src/RetailFlow.Api')
    dotnet tool restore
    dotnet ef migrations has-pending-model-changes @projectOptions -- --environment Development
    $manifest = dotnet ef migrations list --no-connect --json --no-build @projectOptions -- --environment Development |
        Out-String | ConvertFrom-Json
    $ids = @($manifest | ForEach-Object id)
    if (!$ids.Count -or @($ids | Where-Object { $_ -cnotmatch '^[0-9]{14}_[A-Za-z0-9_]+$' }).Count -or
        @($ids | Sort-Object -Unique -CaseSensitive).Count -ne $ids.Count) { throw 'Invalid offline EF migration manifest.' }

    New-Item -ItemType Directory -Path $target | Out-Null
    dotnet ef migrations script 0 --idempotent --no-build @projectOptions --output (Join-Path $target 'migrations.sql') -- --environment Development
    "SET retailflow.release_migrations = '$($ids -join ',')';" |
        Set-Content -LiteralPath (Join-Path $target 'release-manifest.sql') -Encoding ascii
    Copy-Item -LiteralPath @('deploy/azure/migration/preflight.sql', 'deploy/azure/migration/verify.sql',
        'deploy/azure/migration/verify-grants.sql', 'scripts/database-runtime-grants.sql') -Destination $target
    Get-ChildItem -LiteralPath $target -File | Sort-Object Name | ForEach-Object {
        '{0}  {1}' -f (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name
    } | Set-Content -LiteralPath (Join-Path $target 'review.sha256') -Encoding ascii
    "Prepared $($ids.Count) migrations for review in $target."
} finally {
    $env:Database__ConnectionString = $previous
    Pop-Location
}
