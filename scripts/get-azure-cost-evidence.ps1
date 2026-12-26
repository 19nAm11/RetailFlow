#requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)][guid]$SubscriptionId,
    [Parameter(Mandatory)][ValidateSet('rg-retailflow-demo', 'rg-retailflow-staging')][string]$ResourceGroup,
    [ValidateSet('MonthToDate', 'TheLastMonth')][string]$Period = 'MonthToDate'
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$scope = "/subscriptions/$SubscriptionId/resourceGroups/$ResourceGroup"
$target = @('--subscription', $SubscriptionId, '--resource-group', $ResourceGroup, '--only-show-errors', '-o', 'json')
$group = az group show --name $ResourceGroup --subscription $SubscriptionId `
    --query '{id:id,location:location}' --only-show-errors -o json | ConvertFrom-Json
if ($group.id -ne $scope) { throw 'The Azure resource group does not match the requested cost scope.' }

$resources = @(az resource list @target --query '[].{id:id,type:type,location:location,sku:sku.name}' | ConvertFrom-Json)
$apps = @(az containerapp list @target `
    --query '[].{id:id,profile:properties.workloadProfileName,min:properties.template.scale.minReplicas,max:properties.template.scale.maxReplicas,containers:properties.template.containers[].{cpu:resources.cpu,memory:resources.memory}}' |
    ConvertFrom-Json)
$databases = @(az postgres flexible-server list @target `
    --query '[].{id:id,sku:sku.name,tier:sku.tier,state:state,version:version,storage:storage,backup:backup}' | ConvertFrom-Json)

$query = @{
    type = 'ActualCost'
    timeframe = $Period
    dataset = @{
        granularity = 'Daily'
        aggregation = @{ totalCost = @{ name = 'PreTaxCost'; function = 'Sum' } }
        grouping = @(@{ name = 'ResourceId'; type = 'Dimension' }, @{ name = 'ServiceName'; type = 'Dimension' })
    }
}
$path = "$scope/providers/Microsoft.CostManagement/query"
$next = "https://management.azure.com${path}?api-version=2025-03-01"
$pages = [System.Collections.Generic.List[object]]::new()
$visited = [System.Collections.Generic.HashSet[string]]::new()
$bodyFile = New-TemporaryFile
try {
    $query | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $bodyFile.FullName
    while ($next) {
        $uri = [uri]$next
        if ($uri.Scheme -ne 'https' -or $uri.Host -ne 'management.azure.com' -or !$uri.IsDefaultPort -or
            $uri.UserInfo -or $uri.AbsolutePath -ne $path -or !$visited.Add($next) -or $pages.Count -ge 100) {
            throw 'Unexpected or repeated Cost Management continuation for the requested scope.'
        }
        # Cost Management query uses POST for a read-only query over billed usage.
        $response = az rest --method post --url $uri.AbsoluteUri --body "@$($bodyFile.FullName)" `
            --subscription $SubscriptionId --only-show-errors -o json
        if (!$response -and !$pages.Count) { break }
        $page = ($response | ConvertFrom-Json).properties
        if (!$page.columns -or !$page.PSObject.Properties['rows']) { throw 'Cost Management returned an invalid cost page.' }
        $pages.Add(@{ columns = $page.columns; rows = $page.rows })
        $next = $page.nextLink
    }
} finally {
    Remove-Item -LiteralPath $bodyFile.FullName -Force
}

[ordered]@{
    capturedUtc = [DateTimeOffset]::UtcNow.ToString('o')
    scope = $group.id
    groupLocation = $group.location
    inventory = $resources
    containerApps = $apps
    postgresServers = $databases
    period = $Period
    costStatus = if (($pages | Measure-Object -Property { $_.rows.Count } -Sum).Sum -gt 0) { 'RowsReturned' } else { 'NoRowsReturned' }
    costPages = $pages.ToArray()
} | ConvertTo-Json -Depth 20
