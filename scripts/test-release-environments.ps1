#requires -Version 7.3
# GET only. Use -Authenticated for policies hidden from public callers.
param([switch]$Authenticated, [switch]$SoloMaintainer,
    [ValidateSet('registry-publication','staging','demo')]
    [string[]]$Environments = @('registry-publication','staging','demo'))
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if ($SoloMaintainer -and ($Environments.Count -ne 1 -or $Environments[0] -cne 'registry-publication')) {
    throw 'Solo maintainer mode is restricted to registry-publication.'
}
if ($SoloMaintainer -and $env:RETAILFLOW_REGISTRY_APPROVAL_MODE -cne 'solo-maintainer') {
    throw 'Solo maintainer mode requires RETAILFLOW_REGISTRY_APPROVAL_MODE=solo-maintainer.'
}

function Read-GitHubPolicy([string]$Path) {
    $endpoint = "repos/19nAm11/RetailFlow$Path"
    if ($Authenticated) {
        return gh api --method GET $endpoint | ConvertFrom-Json -Depth 30
    }
    Invoke-RestMethod -Method Get -Uri "https://api.github.com/$endpoint" -MaximumRedirection 0 -TimeoutSec 20
}

$repo = Read-GitHubPolicy ''
if ($repo.id -ne 1488021785 -or $repo.owner.id -ne 152762472 -or $repo.full_name -cne '19nAm11/RetailFlow' -or $repo.fork -ne $false) {
    throw 'GitHub repository does not match the immutable federation subject.'
}
$rules = Read-GitHubPolicy '/rules/branches/main'
if (!($rules | Where-Object { $_.type -eq 'required_status_checks' -and
    $_.parameters.required_status_checks.context -ccontains 'PR quality gate' })) {
    throw 'Missing PR quality gate on main.'
}
$list = Read-GitHubPolicy '/environments?per_page=100'
$issues = foreach ($name in $Environments) {
    if ($list.environments.name -cnotcontains $name) {
        "$name missing or not visible"
        continue
    }
    $envPolicy = Read-GitHubPolicy "/environments/$name"
    $review = @($envPolicy.protection_rules | Where-Object type -eq 'required_reviewers')
    if ($envPolicy.name -cne $name) { "$name policy could not be verified"; continue }
    if ($SoloMaintainer) {
        if ($null -eq $envPolicy.protection_rules -or $review.Count -ne 0) {
            "$name solo mode requires a visible policy without a reviewer gate"
        }
    } elseif ($review.Count -ne 1 -or !$review[0].reviewers.Count -or $review[0].prevent_self_review -ne $true) {
        "$name needs independent approval"
    }
    if ($envPolicy.deployment_branch_policy.custom_branch_policies -ne $true -or
        $envPolicy.deployment_branch_policy.protected_branches -ne $false) {
        "$name requires selected branches"
        continue
    }
    $policy = Read-GitHubPolicy "/environments/$name/deployment-branch-policies"
    if ($policy.total_count -ne 1 -or $policy.branch_policies.Count -ne 1 -or
        $policy.branch_policies[0].name -cne 'main' -or $policy.branch_policies[0].type -cne 'branch') {
        "$name permits a different branch or tag"
    }
}
if ($issues) { throw "Release hold. $($issues -join '. ')." }
if ($SoloMaintainer) {
    Write-Host 'Solo maintainer mode active for registry-publication. No independent human approval is required.'
} else {
    'Repository IDs, required check, independent review and main-only policies verified. Check administrator bypass and effective Azure grants separately.'
}
