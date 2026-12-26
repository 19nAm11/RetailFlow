$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/../../scripts/image-policy.ps1"
$target = @{ Class = 'os-pkgs'; Vulnerabilities = @() }
$report = @{
    SchemaVersion = 2
    Metadata = @{ OS = @{ Family = 'alpine' }; ImageID = 'sha256:test' }
    Results = @($target)
}
if ((Get-ImageAssessment frontend runtime $report).blocked) { throw 'Clean image rejected.' }
$target.Secrets = @(@{ Match = 'private-test-marker' })
$assessment = Get-ImageAssessment frontend runtime $report
if (!$assessment.blocked -or $assessment.secretMatches -ne 1 -or ($assessment | ConvertTo-Json -Depth 8) -match 'private-test-marker') {
    throw 'Image secret gate failed to block or disclosed match details.'
}
$target.Remove('Secrets')
$target.Vulnerabilities = @(
    @{ Severity = 'HIGH'; VulnerabilityID = 'example-1'; FixedVersion = '2' }
    @{ Severity = 'CRITICAL'; VulnerabilityID = 'example-2' }
)
$result = Get-ImageAssessment frontend runtime $report
if (!$result.blocked -or $result.highCritical -ne 2 -or $result.fixableHighCritical -ne 1) {
    throw 'High or unfixed critical finding lost.'
}
$target.Vulnerabilities = @($target.Vulnerabilities[1])
if (!(Get-ImageAssessment frontend runtime $report).blocked) { throw 'Unfixed critical bypass.' }
if ((Get-ImageAssessment redis development $report).blocked) { throw 'Wrong service policy.' }
$report.Metadata.OS.EOSL = $true
if (!(Get-ImageAssessment redis development $report).blocked) { throw 'Unsupported OS accepted.' }
foreach ($case in @(@{ name = 'api'; report = $report }, @{ name = 'frontend'; report = @{} })) {
    $failed = $false
    try { $null = Get-ImageAssessment $case.name runtime $case.report } catch { $failed = $true }
    if (!$failed) { throw 'Incomplete report accepted.' }
}
Write-Host 'Image policy regression checks passed.'
