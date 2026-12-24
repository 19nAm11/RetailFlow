# A filtered run can report success while omitting individual theory cases.
function Get-RequiredIntegrationCases {
    $actors = 'Missing', 'WrongAudience', 'Unknown', 'Disabled', 'Pending', 'Unassigned', 'AdminWithoutMfa',
        'Admin', 'Manager', 'Associate', 'Viewer', 'OtherManager', 'OtherAssociate', 'OtherViewer'
    foreach ($actor in $actors) {
        "PermissionMatrixCoversEveryProtectedOperation(actor: $actor)"
    }
    'CheckpointFReservesExactly100Of500ConcurrentHttpOrders'
    'OrderCommitsWhileRabbitMqIsStoppedAndBothConsumersRecover'
    'ApiProcessExitRecoversWithOriginalKey(afterCommit: False)'
    'ApiProcessExitRecoversWithOriginalKey(afterCommit: True)'
    'DispatcherProcessExitAfterConfirmationRecoversAtRealLeaseExpiry'
    'RestrictedInfrastructureAccountsRunBusinessWorkButCannotAdminister'
    'ExistingSchemaCanTransferToMigrationOwnerWithoutLosingData'
}

function Assert-PassingTestRun([xml]$Report, [string]$Assembly) {
    $run = $Report.TestRun
    $counters = $run.ResultSummary.Counters
    $total = [int]$counters.total
    $tests = @($run.TestDefinitions.UnitTest | Where-Object {
        [IO.Path]::GetFileName($_.storage) -eq "$Assembly.dll"
    })
    $results = @($run.Results.UnitTestResult)
    if ($run.ResultSummary.outcome -ne 'Completed' -or $total -le 0 -or
        $total -ne $tests.Count -or $total -ne $results.Count -or
        $total -ne [int]$counters.executed -or $total -ne [int]$counters.passed -or
        ($results | Where-Object outcome -ne 'Passed')) {
        throw "Expected a complete, nonempty TRX with only passed tests in $Assembly."
    }

    if ($Assembly -eq 'RetailFlow.IntegrationTests') {
        $names = $results.testName
        foreach ($case in Get-RequiredIntegrationCases) {
            if ($names -cnotcontains "RetailFlow.IntegrationTests.AccessPolicyTests.$case") {
                throw "Missing mandatory integration scenario $case."
            }
        }
    }
}

function Assert-ResolvedDependencies([string]$Layer, [hashtable]$Assets) {
    $allowed = @{
        Domain = @()
        Application = @('Domain')
        Infrastructure = @('Domain', 'Application')
        Api = @('Domain', 'Application', 'Infrastructure')
        Worker = @('Domain', 'Application', 'Infrastructure')
    }
    if (!$allowed.ContainsKey($Layer) -or $Assets.project.restore.projectName -ne "RetailFlow.$Layer" -or
        !$Assets.targets.ContainsKey('net10.0') -or $null -eq $Assets.libraries) {
        throw "Missing or unexpected restore graph for $Layer."
    }
    foreach ($entry in $Assets.libraries.GetEnumerator()) {
        $name = $entry.Key.Split('/')[0]
        if ($Layer -eq 'Domain' -and $entry.Value.type -eq 'package') {
            throw "Review external Domain dependency $name."
        }
        if ($entry.Value.type -eq 'project' -and $name -notin @($allowed[$Layer] | ForEach-Object { "RetailFlow.$_" })) {
            throw "Unexpected project dependency from $Layer to $name."
        }
    }
}

# Compare raw counts before any display rounding.
function Assert-CoverageFloors([object[]]$Rows) {
    # Minimum line and branch percentages respectively. See docs/quality-gates.md.
    $floors = @{
        'unit/RetailFlow.Domain'             = 90, 90
        'unit/RetailFlow.Application'        = 55, 60
        'combined/RetailFlow.Domain'         = 95, 90
        'combined/RetailFlow.Application'    = 95, 90
        'combined/RetailFlow.Api'            = 90, 85
        'combined/RetailFlow.Infrastructure' = 90, 80
        'combined/RetailFlow.Worker'         = 70, 55
    }
    $failures = foreach ($row in $Rows) {
        $key = "$($row.Scope)/$($row.Assembly)"
        if (!$floors.ContainsKey($key)) { throw "Unknown or duplicate coverage row $key." }
        $lines, $branches = $floors[$key]
        $floors.Remove($key)
        foreach ($metric in 'Lines', 'Branches') {
            $minimum = if ($metric -eq 'Lines') { $lines } else { $branches }
            $hit = [long]$row."${metric}Covered"
            $total = [long]$row."${metric}Total"
            if ($total -le 0 -or $hit -gt $total -or $hit * 100 -lt $total * $minimum) {
                "$key $metric $hit/$total requires at least $minimum%."
            }
        }
    }
    if ($floors.Count) { throw "Missing coverage for $($floors.Keys -join ', ')." }
    if ($failures) { throw ($failures -join [Environment]::NewLine) }
    Write-Host 'All unit and combined coverage floors passed.'
}
