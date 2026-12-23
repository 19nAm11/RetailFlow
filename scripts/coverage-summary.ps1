param([Parameter(Mandatory)][string]$ResultsDirectory)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/quality-gates.ps1"
$core = 'RetailFlow.Domain', 'RetailFlow.Application'
$adapters = 'RetailFlow.Infrastructure', 'RetailFlow.Api', 'RetailFlow.Worker'
$gaps = [System.Collections.Generic.List[object]]::new()

function Read-CoverageReport([string]$scope, [string[]]$expected) {
    $path = Join-Path $ResultsDirectory "$scope/coverage"
    $modules = Get-Content -LiteralPath "$path.json" -Raw | ConvertFrom-Json -AsHashtable
    [xml]$xml = Get-Content -LiteralPath "$path.cobertura.xml" -Raw
    $packages = @($xml.SelectNodes('/coverage/packages/package'))
    if ($packages.Count -ne $expected.Count -or (Compare-Object $expected @($packages.name)) -or
        (Compare-Object @($expected | ForEach-Object { "$_.dll" }) @($modules.Keys))) {
        throw "Unexpected assembly set in $path. Expected $($expected -join ', ')."
    }

    $rows = foreach ($name in $expected) {
        $business = $name -in $core
        $lines = $covered = $branches = $taken = 0
        # A branch can have no corresponding sequence point in its method. Cobertura omits
        # these from class/line details, but includes them in the root counters.
        foreach ($document in $modules["$name.dll"].GetEnumerator()) {
            $file = $document.Key.Replace('\', '/') -replace '^.*/src/', ''
            if ($file -match '(^|/)(obj|Migrations)/|\.(g|generated|Designer)\.cs$') {
                throw "Unexpected generated or migration source in coverage: $file"
            }
            foreach ($class in $document.Value.Values) {
                foreach ($method in $class.Values) {
                    $missing = @{}
                    foreach ($branch in $method.Branches) {
                        $branches++
                        if ($branch.Hits -gt 0) { $taken++ }
                        elseif ($business) { $missing[[string]$branch.Line]++ }
                    }
                    foreach ($line in $method.Lines.GetEnumerator()) {
                        $lines++
                        if ($line.Value -gt 0) { $covered++ }
                        elseif ($business) { $missing[$line.Key] ??= 0 }
                    }
                    foreach ($number in $missing.Keys) {
                        $gaps.Add([pscustomobject]@{
                            Scope = $scope
                            Assembly = $name
                            File = $file
                            Line = [int]$number
                            LineHit = if ($method.Lines.Contains($number)) { $method.Lines[$number] -gt 0 } else { $null }
                            MissingBranches = $missing[$number]
                        })
                    }
                }
            }
        }
        if (!$covered -or !$branches) { throw "Missing line hits or branch instrumentation for $name in $path." }
        [pscustomobject]@{
            Scope = $scope
            Area = if ($business) { 'Business' } else { 'Adapter' }
            Assembly = $name
            LinesCovered = $covered
            LinesTotal = $lines
            BranchesCovered = $taken
            BranchesTotal = $branches
        }
    }
    $totals = @{
        LinesCovered = 'lines-covered'
        LinesTotal = 'lines-valid'
        BranchesCovered = 'branches-covered'
        BranchesTotal = 'branches-valid'
    }
    foreach ($field in $totals.Keys) {
        if (($rows | Measure-Object -Property $field -Sum).Sum -ne [int]$xml.coverage.GetAttribute($totals[$field])) {
            throw "Assembly totals disagree with $field in $path."
        }
    }
    $rows
}

function Format-CoverageRatio([int]$covered, [int]$total) {
    # Round down to two decimals as Coverlet does in its console table.
    $percent = [Math]::Floor(10000.0 * $covered / $total) / 100
    "$covered/$total ($($percent.ToString('F2', [cultureinfo]::InvariantCulture))%)"
}

$unit = @(Read-CoverageReport 'unit' $core)
$combined = @(Read-CoverageReport 'combined' ($core + $adapters))
foreach ($before in $unit) {
    $after = $combined | Where-Object Assembly -eq $before.Assembly
    if ($after.LinesTotal -ne $before.LinesTotal -or $after.BranchesTotal -ne $before.BranchesTotal -or
        $after.LinesCovered -lt $before.LinesCovered -or $after.BranchesCovered -lt $before.BranchesCovered) {
        throw "Inconsistent merge for $($before.Assembly). Check the build and Coverlet input."
    }
}

$rows = $unit + $combined
$markdown = @(
    '## RetailFlow .NET coverage'
    ''
    '| Scope | Area | Assembly | Lines | Branches |'
    '| --- | --- | --- | ---: | ---: |'
    foreach ($row in ($rows | Sort-Object Scope, Area, Assembly -Descending)) {
        $lines = Format-CoverageRatio $row.LinesCovered $row.LinesTotal
        $branches = Format-CoverageRatio $row.BranchesCovered $row.BranchesTotal
        "| $($row.Scope) | $($row.Area) | $($row.Assembly) | $lines | $branches |"
    }
    ''
    'Combined coverage merges unit and integration hits. Test assemblies, generated sources, migrations and automatic property accessors are excluded.'
)
$rows | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $ResultsDirectory 'summary.json') -Encoding utf8
ConvertTo-Json -InputObject @($gaps | Sort-Object Scope, File, Line) |
    Set-Content -LiteralPath (Join-Path $ResultsDirectory 'business-gaps.json') -Encoding utf8
$markdown | Set-Content -LiteralPath (Join-Path $ResultsDirectory 'summary.md') -Encoding utf8
$markdown | Write-Host
if ($env:GITHUB_STEP_SUMMARY) {
    $markdown | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Encoding utf8
}
Assert-CoverageFloors $rows
