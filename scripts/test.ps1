$ErrorActionPreference = 'Stop'

$runId = [Guid]::NewGuid().ToString('N')
$resultsDirectory = New-Item -ItemType Directory -Path (Join-Path 'TestResults/ci' $runId) -Force

dotnet test RetailFlow.slnx --configuration Release --no-build --no-restore -m:1 --logger 'trx;LogFilePrefix=retailflow' --results-directory $resultsDirectory.FullName
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

$integrationPassed = $false
foreach ($file in Get-ChildItem -LiteralPath $resultsDirectory.FullName -Filter '*.trx' -File -Recurse) {
    [xml]$report = Get-Content -LiteralPath $file.FullName -Raw
    $counters = $report.TestRun.ResultSummary.Counters
    if ($null -eq $counters -or [int]$counters.total -ne [int]$counters.passed) {
        throw "The test report contains non-passing outcomes or missing counters in $($file.Name)."
    }

    $integrationIds = $report.TestRun.TestDefinitions.UnitTest |
        Where-Object { [IO.Path]::GetFileName($_.storage) -eq 'RetailFlow.IntegrationTests.dll' } |
        ForEach-Object { $_.id }
    $passedIntegrationResults = $report.TestRun.Results.UnitTestResult |
        Where-Object { $_.outcome -eq 'Passed' -and $integrationIds -contains $_.testId }
    if ($passedIntegrationResults) {
        $integrationPassed = $true
    }
}

if (-not $integrationPassed) {
    throw 'No passing RetailFlow integration test was reported.'
}
