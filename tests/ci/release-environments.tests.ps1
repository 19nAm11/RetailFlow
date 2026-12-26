#requires -Version 7.3
$ErrorActionPreference = 'Stop'
function Invoke-RestMethod($Method,$Uri,$MaximumRedirection,$TimeoutSec) {
    $base = 'https://api.github.com/repos/19nAm11/RetailFlow'
    if ($Method -cne 'Get' -or !$Uri.StartsWith($base) -or $MaximumRedirection -ne 0) { throw 'Unexpected access.' }
    switch ($Uri.Substring($base.Length)) {
        '' { return @{ id=1488021785; owner=@{ id=152762472 }; full_name='19nAm11/RetailFlow'; fork=$false } }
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
    @{ name=$Uri.Split('/')[-1]; protection_rules=@(@{
        type='required_reviewers'; reviewers=@('fixture'); prevent_self_review=$case -ne 'self'
    }); deployment_branch_policy=@{custom_branch_policies=$true; protected_branches=$false} }
}
$check = Join-Path $PSScriptRoot '../../scripts/test-release-environments.ps1'
$case = 'valid'
$null = & $check
foreach ($case in 'self','tag') {
    try { & $check; throw 'Unsafe deployment policy accepted.' }
    catch { if ($_.Exception.Message -notlike 'Release hold.*') { throw } }
}
'Simulated GitHub environment review and branch restrictions passed.'
