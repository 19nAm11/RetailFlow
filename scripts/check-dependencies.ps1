#requires -Version 7.3
param([switch]$Online)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/compose-images.ps1"
$root = Split-Path -Parent $PSScriptRoot
$null = Get-RetailFlowImages
foreach ($dir in 'frontend', 'deploy') {
    $bases = @(Get-Content "$root/$dir/Dockerfile" | Where-Object { $_ -match '^\s*FROM\s' })
    if (!$bases.Count -or $bases[0] -cnotmatch '^FROM [\w./-]+:[\w.-]+@sha256:[0-9a-f]{64}( AS runtime)?$') {
        throw "Pin the $dir base image by digest."
    }
    $allowedStages = if ($dir -eq 'deploy') {
        '^FROM (?:runtime AS api|mcr\.microsoft\.com/dotnet/sdk:10\.[\w.-]+@sha256:[0-9a-f]{64} AS api-restore|api-restore AS api-build|api-build AS api-publish)$'
    } else {
        '(?!)'
    }
    foreach ($stage in ($bases | Select-Object -Skip 1)) {
        if ($stage -cnotmatch $allowedStages) { throw "Unexpected or unpinned stage in $dir" }
    }
}
$workerStages = @(Get-Content "$root/deploy/worker/Dockerfile" | Where-Object { $_ -match '^\s*FROM\s' })
if ($workerStages.Count -ne 4 -or
    $workerStages[0] -cnotmatch '^FROM mcr\.microsoft\.com/dotnet/sdk:10\.[\w.-]+@sha256:[0-9a-f]{64} AS restore$' -or
    $workerStages[1] -cne 'FROM restore AS build' -or $workerStages[2] -cne 'FROM build AS publish' -or
    $workerStages[3] -cnotmatch '^FROM mcr\.microsoft\.com/dotnet/aspnet:10\.[\w.-]+@sha256:[0-9a-f]{64} AS runtime$') {
    throw 'Expected digest-pinned .NET 10 Worker SDK and runtime stages.'
}
foreach ($utility in 'migration','staging-smoke','database-init') {
    $base = @(Get-Content "$root/deploy/azure/$utility/Dockerfile" | Where-Object { $_ -match '^\s*FROM\s' })
    $pattern = if ($utility -eq 'database-init') {
        '^FROM docker\.io/library/postgres:18\.\d+[\w.-]*@sha256:[0-9a-f]{64}$'
    } else {
        '^FROM postgres:[\w.-]+@sha256:[0-9a-f]{64}$'
    }
    if ($base.Count -ne 1 -or $base[0] -cnotmatch $pattern) {
        throw "Pin the $utility PostgreSQL client base by digest."
    }
}
$manifest = Get-Content "$root/frontend/package.json" -Raw | ConvertFrom-Json -AsHashtable
foreach ($section in 'dependencies','devDependencies') {
    foreach ($version in $manifest[$section].Values) {
        if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Pin exact stable npm versions in $section." }
    }
}

# Require one auditable uses statement per line. Keep the version comment for advisory matching.
$actions = @{}
foreach ($workflow in Get-ChildItem "$root/.github/workflows" -File -Include '*.yml','*.yaml' -Recurse) {
    foreach ($line in Get-Content $workflow.FullName) {
        if ($line -notmatch '\buses\s*:') { continue }
        if ($workflow.Name -ceq 'deploy-staging.yml' -and $line -cmatch '^    uses: \./\.github/workflows/ci\.yml$') { continue }
        if ($line -cnotmatch '^\s*(?:-\s+)?uses: (actions/(?:checkout|setup-node|setup-dotnet|upload-artifact|download-artifact)|Azure/login)@([a-f0-9]{40}) # v(\d+\.\d+\.\d+)\s*$') {
            throw "Unreviewed action or missing full SHA and release comment in $($workflow.Name)."
        }
        $name, $sha, $version = $Matches[1], $Matches[2], $Matches[3]
        if ($actions[$name] -and $actions[$name].Pin -ne "$version@$sha") { throw "Inconsistent $name pins" }
        $actions[$name] = @{ Pin = "$version@$sha"; Sha = $sha; Version = $version }
    }
}
if (!$actions.Count) { throw 'No workflow actions found.' }
Write-Host "Checked Docker, npm and $($actions.Count) action pins."
if (!$Online) { return }
$headers = @{ Accept = 'application/vnd.github+json' }
if ($env:GH_TOKEN) { $headers.Authorization = "Bearer $env:GH_TOKEN" }
foreach ($name in $actions.Keys) {
    $version = $actions[$name].Version
    $commit = Invoke-RestMethod "https://api.github.com/repos/$name/commits/v$version" -Headers $headers
    if ($commit.sha -cne $actions[$name].Sha) { throw "$name v$version no longer resolves to the reviewed SHA." }
    $spec = [uri]::EscapeDataString("$name@$version")
    $results = Invoke-WebRequest "https://api.github.com/advisories?ecosystem=actions&affects=$spec&per_page=100" -Headers $headers
    if ($results.Headers.Link -match 'rel="next"' -or $results.Content -notmatch '^\s*\[') {
        throw 'Incomplete GitHub advisory response.'
    }
    $advisories = ConvertFrom-Json -InputObject $results.Content -NoEnumerate
    Write-Host "$name v$version reported advisories = $($advisories.Count)"
    foreach ($entry in $advisories) {
        Write-Warning "$name $($entry.ghsa_id) $($entry.severity)"
        if ($entry.severity -in 'high','critical') { throw "Patch $name before merging." }
    }
}
