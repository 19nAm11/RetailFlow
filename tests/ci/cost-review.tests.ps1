#requires -Version 7.3
$ErrorActionPreference = 'Stop'
$scriptPath = Join-Path $PSScriptRoot '../../scripts/get-azure-cost-evidence.ps1'
$subscription = [guid]'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'
$fixtureGroup = 'rg-retailflow-demo'
$scope = "/subscriptions/$subscription/resourceGroups/$fixtureGroup"
$endpoint = "https://management.azure.com$scope/providers/Microsoft.CostManagement/query"
$columns = @(@{ name = 'PreTaxCost'; type = 'Number' }, @{ name = 'Currency'; type = 'String' })
$scenario = 'paged'
$requestState = @{ Count = 0 }

function az {
    if ($subscription -notin $args) { throw 'Missing explicit subscription.' }
    if ($args[0] -ceq 'group' -and $args[1] -ceq 'show' -and $fixtureGroup -in $args) {
        $id = if ($scenario -ceq 'wrong-group') { "$scope-other" } else { $scope }
        return @{ id = $id; location = 'eastus2' } | ConvertTo-Json -Compress
    }
    if ($fixtureGroup -in $args -and $args[0] -in @('resource', 'containerapp', 'postgres') -and 'list' -in $args) {
        return '[{"id":"fixture"}]'
    }
    if ($args[0] -cne 'rest' -or 'post' -notin $args) { throw 'Unexpected operation in a read-only snapshot.' }
    $url = [uri]$args[([Array]::IndexOf($args, '--url')) + 1]
    if ($url.GetLeftPart([UriPartial]::Path) -ne $endpoint) { throw 'Unexpected cost query scope.' }
    $bodyArg = $args[([Array]::IndexOf($args, '--body')) + 1]
    $query = Get-Content -LiteralPath $bodyArg.Substring(1) -Raw | ConvertFrom-Json
    if ($query.type -cne 'ActualCost' -or $query.timeframe -cne 'TheLastMonth' -or
        $query.dataset.granularity -cne 'Daily' -or ($query.dataset.grouping.name -join ',') -cne 'ResourceId,ServiceName') {
        throw 'Unexpected reporting window or aggregation.'
    }
    $requestState.Count++
    if ($scenario -ceq 'denied') { throw 'Fixture has no billing permission.' }
    if ($scenario -ceq 'empty') { return }
    $continuation = if ($scenario -ceq 'wrong-continuation') {
        'https://example.invalid/cost-query'
    } elseif ($requestState.Count -eq 1 -or $scenario -ceq 'repeat-continuation') {
        "${endpoint}?api-version=2025-03-01&next=fixture"
    }
    @{ properties = @{ columns = $columns; rows = @(, @($requestState.Count, 'USD')); nextLink = $continuation } } |
        ConvertTo-Json -Compress -Depth 7
}

function Invoke-Fixture {
    & $scriptPath -SubscriptionId $subscription -ResourceGroup $fixtureGroup -Period TheLastMonth | ConvertFrom-Json
}

function Assert-Refused([string]$Expected, [int]$QueryCount) {
    $requestState.Count = 0
    try { Invoke-Fixture | Out-Null; throw 'A rejected snapshot succeeded.' }
    catch { if ($_.Exception.Message -notlike "*$Expected*") { throw } }
    if ($requestState.Count -ne $QueryCount) { throw 'The snapshot processed an unapproved query.' }
}

$report = Invoke-Fixture
if ($report.scope -cne $scope -or $report.period -cne 'TheLastMonth' -or $report.inventory.Count -ne 1 -or
    $report.containerApps.Count -ne 1 -or $report.postgresServers.Count -ne 1 -or $requestState.Count -ne 2 -or
    $report.costStatus -cne 'RowsReturned' -or $report.costPages.Count -ne 2 -or
    $report.costPages[1].rows[0][0] -ne 2 -or $report.costPages[1].rows[0][1] -cne 'USD') {
    throw 'The snapshot lost the inventory or part of the cost response.'
}
$scenario = 'empty'
$report = Invoke-Fixture
if ($report.costStatus -cne 'NoRowsReturned' -or $report.costPages.Count -ne 0) {
    throw 'Absent billing data must not be reported as observed zero spend.'
}
$scenario = 'wrong-group'
Assert-Refused 'does not match the requested cost scope' 0
$scenario = 'wrong-continuation'
Assert-Refused 'Unexpected or repeated Cost Management continuation' 1
$scenario = 'repeat-continuation'
Assert-Refused 'Unexpected or repeated Cost Management continuation' 2
$scenario = 'denied'
Assert-Refused 'no billing permission' 1
'Cost evidence snapshot passed for scoped queries, pagination, absent data and failures.'
