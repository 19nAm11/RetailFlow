param([switch]$Coverage)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/quality-gates.ps1"
if ($env:RETAILFLOW_TEST_POSTGRES -or $env:RETAILFLOW_TEST_RABBITMQ -or $env:RETAILFLOW_TEST_RABBITMQ_CTL) {
    throw 'The full suite includes fault tests. Clear external test overrides and use disposable containers.'
}
foreach ($layer in 'Domain', 'Application', 'Infrastructure', 'Api', 'Worker') {
    $assets = Get-Content -LiteralPath "src/RetailFlow.$layer/obj/project.assets.json" -Raw | ConvertFrom-Json -AsHashtable
    Assert-ResolvedDependencies $layer $assets
}
Write-Host 'Verified resolved .NET project boundaries.'
$runId = [Guid]::NewGuid().ToString('N')
$resultsDirectory = New-Item -ItemType Directory -Path (Join-Path 'TestResults/ci' $runId)
Write-Host "Test reports: $($resultsDirectory.FullName)"

# Keep the two TRX files independent. Coverlet adds the unit hits to the integration
# run by source location, so code exercised by both suites counts only once.
foreach ($suite in 'Unit', 'Integration') {
    $assembly = "RetailFlow.${suite}Tests"
    $output = if ($suite -eq 'Unit') { 'unit' } else { 'combined' }
    $options = @()
    if ($Coverage) {
        $path = Join-Path $resultsDirectory.FullName "$output/coverage"
        $options = @('-p:CollectCoverage=true', "-p:CoverletOutput=$path")
        if ($suite -eq 'Integration') {
            $unitReport = Join-Path $resultsDirectory.FullName 'unit/coverage.json'
            if (!(Test-Path -LiteralPath $unitReport -PathType Leaf)) { throw 'Missing unit coverage for merge.' }
            $options += "-p:MergeWith=$unitReport"
        }
    }

    dotnet test "tests/$assembly/$assembly.csproj" --configuration Release --no-build --no-restore -m:1 `
        --logger "trx;LogFileName=$assembly.trx" --results-directory $resultsDirectory.FullName @options
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    [xml]$report = Get-Content -LiteralPath (Join-Path $resultsDirectory.FullName "$assembly.trx") -Raw
    Assert-PassingTestRun $report $assembly
}

if ($Coverage) {
    & "$PSScriptRoot/coverage-summary.ps1" -ResultsDirectory $resultsDirectory.FullName
}
