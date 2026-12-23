$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/../../scripts/quality-gates.ps1"

function Assert-Rejected([scriptblock]$Check, [string]$Expected) {
    try { & $Check }
    catch {
        if ($_.Exception.Message -notlike "*$Expected*") { throw }
        return
    }
    throw "Expected rejection for $Expected."
}

[xml]$trx = @'
<TestRun>
  <ResultSummary outcome="Completed"><Counters total="1" executed="1" passed="1"/></ResultSummary>
  <TestDefinitions><UnitTest storage="Demo.dll"/></TestDefinitions>
  <Results><UnitTestResult outcome="Passed"/></Results>
</TestRun>
'@
Assert-PassingTestRun $trx Demo
Assert-Rejected { Assert-PassingTestRun $trx WrongAssembly } 'TRX'
Assert-Rejected { Assert-PassingTestRun ([xml]'<TestRun/>') Demo } 'TRX'
$partial = [xml]$trx.OuterXml.Replace('Demo.dll', 'RetailFlow.IntegrationTests.dll')
Assert-Rejected { Assert-PassingTestRun $partial RetailFlow.IntegrationTests } 'Missing mandatory integration'
$cases = @(Get-RequiredIntegrationCases)
function New-SelectedReport([string[]]$Names) {
    $count = $Names.Count
    $definitions = '<UnitTest storage="RetailFlow.IntegrationTests.dll"/>' * $count
    $results = foreach ($name in $Names) {
        "<UnitTestResult outcome='Passed' testName='RetailFlow.IntegrationTests.AccessPolicyTests.$name'/>"
    }
    [xml]"<TestRun>
        <ResultSummary outcome='Completed'><Counters total='$count' executed='$count' passed='$count'/></ResultSummary>
        <TestDefinitions>$definitions</TestDefinitions>
        <Results>$results</Results>
    </TestRun>"
}
Assert-PassingTestRun (New-SelectedReport $cases) RetailFlow.IntegrationTests
foreach ($missing in 'PermissionMatrixCoversEveryProtectedOperation(actor: OtherViewer)',
                      'ApiProcessExitRecoversWithOriginalKey(afterCommit: True)') {
    $filtered = New-SelectedReport ($cases -ne $missing)
    Assert-Rejected { Assert-PassingTestRun $filtered RetailFlow.IntegrationTests } $missing
}
foreach ($outcome in 'NotExecuted', 'Failed', 'Inconclusive') {
    $trx.TestRun.Results.UnitTestResult.outcome = $outcome
    Assert-Rejected { Assert-PassingTestRun $trx Demo } 'TRX'
}

$rows = foreach ($name in 'Domain', 'Application', 'Worker', 'Api', 'Infrastructure') {
    foreach ($scope in 'unit', 'combined') {
        if ($scope -eq 'unit' -and $name -notin 'Domain', 'Application') { continue }
        [pscustomobject]@{
            Scope = $scope
            Assembly = "RetailFlow.$name"
            LinesCovered = 100
            LinesTotal = 100
            BranchesCovered = 100
            BranchesTotal = 100
        }
    }
}
$rows[0].LinesCovered = 90
$rows[1].BranchesCovered = 90
Assert-CoverageFloors $rows
Assert-Rejected { Assert-CoverageFloors $rows[1..6] } 'Missing coverage'
Assert-Rejected { Assert-CoverageFloors ($rows + $rows[0]) } 'duplicate'
$rows[0].LinesCovered = 89
Assert-Rejected { Assert-CoverageFloors $rows } 'unit/RetailFlow.Domain Lines'
$rows[0].LinesCovered = 90
$rows[1].BranchesCovered = 89
Assert-Rejected { Assert-CoverageFloors $rows } 'combined/RetailFlow.Domain Branches'
$assets = @{
    project = @{ restore = @{ projectName = 'RetailFlow.Domain' } }
    targets = @{ 'net10.0' = @{} }
    libraries = @{}
}
Assert-ResolvedDependencies Domain $assets
$assets.libraries['Microsoft.EntityFrameworkCore/10.0.0'] = @{ type = 'package' }
Assert-Rejected { Assert-ResolvedDependencies Domain $assets } 'external Domain dependency'
$assets.project.restore.projectName = 'RetailFlow.Api'
Assert-ResolvedDependencies Api $assets
$assets.libraries['RetailFlow.Worker/1.0.0'] = @{ type = 'project' }
Assert-Rejected { Assert-ResolvedDependencies Api $assets } 'Api to RetailFlow.Worker'
Write-Host 'TRX, dependency and coverage guard tests passed.'
