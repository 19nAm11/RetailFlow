#requires -Version 7.3
$ErrorActionPreference = 'Stop'
function Invoke-RestMethod($Method,$Uri,$MaximumRedirection,$TimeoutSec) {
    $base = 'https://api.github.com/repos/19nAm11/RetailFlow'
    if ($Method -cne 'Get' -or !$Uri.StartsWith($base) -or $MaximumRedirection -ne 0) { throw 'Unexpected access.' }
    switch ($Uri.Substring($base.Length)) {
        '' { return @{ id=1488021785; owner=@{ id=152762472 }; full_name='19nAm11/RetailFlow'; fork=($case -eq 'fork') } }
        '/rules/branches/main' {
            return @{ type='required_status_checks'; parameters=@{ required_status_checks=@(@{context='PR quality gate'}) } }
        }
        '/environments?per_page=100' {
            return @{ environments=@(@{name='staging'},@{name='registry-publication'},@{name='demo'}) }
        }
    }
    if ($Uri.EndsWith('/deployment-branch-policies')) {
        return @{ total_count=1; branch_policies=@(@{ name='main'; type=if ($case -eq 'tag') {'tag'} else {'branch'} }) }
    }
    $policy = @{ name=$Uri.Split('/')[-1]; protection_rules=@(@{
        type='required_reviewers'; reviewers=@('fixture'); prevent_self_review=$case -ne 'self'
    }); deployment_branch_policy=@{custom_branch_policies=$true; protected_branches=$false} }
    if ($case -in 'solo','tag','fork') { $policy.protection_rules = @() }
    return $policy
}
$check = Join-Path $PSScriptRoot '../../scripts/test-release-environments.ps1'
$case = 'valid'
$null = & $check
foreach ($case in 'self','tag') {
    try { & $check; throw 'Unsafe deployment policy accepted.' }
    catch { if ($_.Exception.Message -notlike 'Release hold.*') { throw } }
}
'Simulated GitHub environment review and branch restrictions passed.'
$previous = $env:RETAILFLOW_REGISTRY_APPROVAL_MODE
try {
    $case = 'solo'
    $env:RETAILFLOW_REGISTRY_APPROVAL_MODE = ''
    try { & $check -SoloMaintainer -Environments registry-publication; throw 'Missing opt-in accepted.' }
    catch { if ($_.Exception.Message -notmatch 'requires RETAILFLOW_REGISTRY_APPROVAL_MODE') { throw } }
    $env:RETAILFLOW_REGISTRY_APPROVAL_MODE = 'solo-maintainer'
    & $check -SoloMaintainer -Environments registry-publication
    foreach ($environment in 'staging','demo') {
        try { & $check -SoloMaintainer -Environments $environment; throw 'Solo mode accepted outside the registry.' }
        catch { if ($_.Exception.Message -notmatch 'restricted to registry-publication') { throw } }
        try { & $check -Environments $environment; throw 'Independent review requirement was relaxed.' }
        catch { if ($_.Exception.Message -notmatch 'needs independent approval') { throw } }
    }
    foreach ($case in 'self','tag','fork') {
        try { & $check -SoloMaintainer -Environments registry-publication; throw 'Unsafe solo policy accepted.' }
        catch { if ($_.Exception.Message -notmatch 'Release hold|immutable federation subject') { throw } }
    }
} finally { $env:RETAILFLOW_REGISTRY_APPROVAL_MODE = $previous }
'Solo mode passed only with explicit opt-in, no reviewer gate and a main-only registry policy.'
