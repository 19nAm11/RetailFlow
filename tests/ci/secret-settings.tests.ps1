$ErrorActionPreference = 'Stop'
$root = Join-Path $PSScriptRoot '../..'
$example = Get-Content -LiteralPath "$root/.env.example"
foreach ($key in @('POSTGRES_PASSWORD','RABBITMQ_DEFAULT_PASS','KC_BOOTSTRAP_ADMIN_PASSWORD',
    'KC_HTTPS_KEY_STORE_PASSWORD','Database__ConnectionString','Messaging__ConnectionUri','Redis__ConnectionString')) {
    $entries = @($example -match "^\s*$key\s*=")
    if ($entries.Count -ne 1 -or $entries[0] -cne "$key=") { throw "Expected a single empty $key placeholder." }
}
foreach ($service in @('Api','Worker')) {
    foreach ($file in Get-ChildItem "$root/src/RetailFlow.$service/appsettings*.json") {
        $settings = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json
        if ($settings.Database.ConnectionString -or $settings.Messaging.ConnectionUri -or $settings.Redis.ConnectionString) {
            throw 'Application settings must leave private connection values unset.'
        }
    }
}
$realm = Get-Content -LiteralPath "$root/config/keycloak/retailflow-dev-realm.json" -Raw | ConvertFrom-Json
foreach ($client in $realm.clients) {
    if (!$client.publicClient -or $client.secret) { throw 'Expected a public SPA without client secrets.' }
}
foreach ($user in $realm.users) {
    if ($user.credentials) { throw 'Development accounts must have no embedded credentials.' }
}

function Test-References($Service, [bool]$Redis, $Expected) {
    $result = & "$root/scripts/container-app-secrets.ps1" -Service $Service -VaultName example-vault -WithRedis:$Redis
    if ($result.env.Count -ne $Expected.Count -or $result.secrets.Count -ne $Expected.Count) {
        throw "Unexpected secret count for $Service."
    }
    foreach ($key in $Expected.Keys) {
        $name = $Expected[$key]
        $envRefs = @($result.env | Where-Object { $_.name -ceq $key })
        $refs = @($result.secrets | Where-Object { $_.name -ceq $name })
        if ($envRefs.Count -ne 1 -or $envRefs[0].secretRef -cne $name -or $envRefs[0].ContainsKey('value') -or
            $refs.Count -ne 1 -or $refs[0].identity -cne 'system' -or $refs[0].ContainsKey('value') -or
            $refs[0].keyVaultUrl -cne "https://example-vault.vault.azure.net/secrets/$name") {
            throw "Invalid $Service binding for $key."
        }
    }
}
Test-References Api $false @{ Database__ConnectionString='retailflow-api-db' }
Test-References Api $true @{ Database__ConnectionString='retailflow-api-db'; Redis__ConnectionString='retailflow-api-redis' }
Test-References Worker $false @{ Database__ConnectionString='retailflow-worker-db'; Messaging__ConnectionUri='retailflow-worker-amqp' }
Test-References Migration $false @{ Database__ConnectionString='retailflow-migration-db' }
Test-References Topology $false @{ Messaging__ConnectionUri='retailflow-topology-amqp' }
Test-References Recovery $false @{ Database__ConnectionString='retailflow-recovery-db'; Messaging__ConnectionUri='retailflow-recovery-amqp' }
Test-References Rebuild $false @{ Database__ConnectionString='retailflow-rebuild-db' }

function Assert-AzureOidcVerification([string]$Text) {
    # Match the complete privileged workflow so new triggers, jobs, inputs or steps require review.
    $approved = @'
name: Verify Azure OIDC
on:
  workflow_dispatch:
permissions: {}
jobs:
'@
    $jobs = [ordered]@{
        'verify-acr-publisher' = @('Verify ACR Publisher Identity', 'registry-publication')
        'verify-staging' = @('Verify Staging Identity', 'staging')
    }
    $jobTemplate = @'
  {0}:
    name: {1}
    runs-on: ubuntu-24.04
    environment: {2}
    permissions:
      contents: read
      id-token: write
    steps:
      - name: Azure Login
        uses: Azure/login@dd104cccd42cbd608de2c6d3d0c5822097a29b4e # v3.1.1
        with:
          client-id: ${{{{ vars.AZURE_CLIENT_ID }}}}
          tenant-id: ${{{{ vars.AZURE_TENANT_ID }}}}
          audience: api://AzureADTokenExchange
          allow-no-subscriptions: true
      - name: Verify Azure ARM token acquisition
        shell: bash
        run: |
          expires_on=$(az account get-access-token \
            --resource https://management.azure.com/ \
            --query expiresOn \
            --output tsv)
          test -n "$expires_on"
          echo "Azure OIDC authentication succeeded."
          echo "ARM token expires at: $expires_on"
'@
    foreach ($job in $jobs.GetEnumerator()) {
        $approved += "`n" + ($jobTemplate -f $job.Key, $job.Value[0], $job.Value[1])
    }
    $normalized = ($Text -split "`n" | Where-Object { $_ -match '\S' }) -join "`n"
    if ($normalized -cne $approved.Replace("`r", '')) {
        throw 'Azure OIDC verification must match the approved manual, read-only workflow and isolated job permissions.'
    }
}

# Require the repository's block style for grants. Test jobs cannot federate.
function Assert-WorkflowPermissions([string]$Name, [string]$Yaml) {
    $allowed = switch -CaseSensitive ($Name) {
        'publish-images.yml' { @{ publish = 'registry-publication' } }
        'deploy-staging.yml' { @{ publish = 'registry-publication'; deploy = 'staging' } }
    }
    $text = $Yaml.Replace("`r", '')
    if ($text -match 'pull_request_target|write-all') { throw "Unsafe workflow trigger or grant in $Name" }
    if ($Name -ceq 'verify-azure-oidc.yml') {
        Assert-AzureOidcVerification $text
        return
    }
    if (!$allowed) {
        if ($text -cnotmatch '(?m)^permissions:\n  contents: read$' -or
            $text -match '\bid-token\b|:\s*["'']?write\b|azure/login@') {
            throw "Unexpected privileged CI configuration in $Name"
        }
        return
    }

    if ($text -cnotmatch '(?m)^permissions: \{\}$' -or $text -match 'pull_request|workflow_run|\$\{\{[^}]*\bsecrets\b') {
        throw "Release workflows require empty default permissions and trusted triggers in $Name"
    }
    $jobs = @{}
    foreach ($match in [regex]::Matches($text, '(?m)^  ([\w-]+):\n(?:^    .*\n|^\n)*')) {
        $jobs[$match.Groups[1].Value] = $match.Value
    }
    if ($Name -ceq 'deploy-staging.yml') {
        $entry = $jobs['required-ci']
        if ($entry -cnotmatch '(?m)^    uses: \./\.github/workflows/ci\.yml$' -or
            $jobs.publish -cnotmatch '(?m)^    needs: required-ci$' -or
            $jobs.deploy -cnotmatch '(?m)^    needs: \[required-ci, publish\]$' -or
            $jobs.publish -match '(?m)^    if:' -or $jobs.deploy -match '(?m)^    if:') {
            throw 'Staging requires successful CI before publication and deployment.'
        }
    } else {
        $entry = $jobs.publish
    }
    $condition = [regex]::Match($entry, '(?m)^    if: (.+)$').Groups[1].Value
    $checks = $condition.Split(' && ')
    if ($checks -cnotcontains "github.ref == 'refs/heads/main'" -or
        $checks -cnotcontains "github.repository == '19nAm11/RetailFlow'" -or
        $checks -cnotcontains 'github.event.repository.fork == false' -or $condition.Contains('||') -or
        ($Name -ceq 'deploy-staging.yml' -and $checks -cnotcontains "vars.RETAILFLOW_STAGING_ENABLED == 'true'")) {
        throw "Missing main branch, repository or release guard in $Name"
    }
    foreach ($job in $allowed.Keys) {
        $block = $jobs[$job]
        $environment = $allowed[$job]
        $targets = if ($Name -eq 'deploy-staging.yml' -and $job -eq 'publish') { 'registry-publication,staging' } else { $environment }
        $policy = "run: ./scripts/test-release-environments.ps1 -Environments $targets"
        if (!$block.Contains($policy) -or $block.IndexOf($policy) -gt $block.IndexOf('uses: Azure/login@')) {
            throw "Missing pre-login protection check for $Name job $job"
        }
        if ($block -cnotmatch "(?m)^    environment: $environment`$" -or
            $block -cnotmatch '(?m)^    permissions:\n      contents: read\n      id-token: write$' -or
            $block -cnotmatch '(?m)^        uses: Azure/login@[a-f0-9]{40} # v[0-9.]+$') {
            throw "Missing scoped release permissions in $Name job $job"
        }
    }
    foreach ($pattern in '(?i)\bid-token\b', '(?i):\s*["'']?write\b', '(?i)azure/login@') {
        if ([regex]::Matches($text, $pattern).Count -ne $allowed.Count) {
            throw "Unexpected release permission in $Name"
        }
    }
}

foreach ($workflow in Get-ChildItem "$root/.github/workflows" -File -Include '*.yml','*.yaml' -Recurse) {
    Assert-WorkflowPermissions $workflow.Name (Get-Content $workflow.FullName -Raw)
}

$stage = Get-Content "$root/.github/workflows/deploy-staging.yml" -Raw
$rejected = @(
    $stage.Replace('environment: staging', 'environment: demo')
    $stage.Replace('test-release-environments.ps1', 'missing.ps1')
    $stage.Replace('permissions: {}', 'permissions: write-all')
    $stage.Replace('  required-ci:', "  required-ci:`n    permissions: { id-token: write }")
    $stage.Replace('contents: read', 'contents: write')
    $stage.Replace('  push:', '  pull_request:')
    $stage.Replace('needs: required-ci', 'if: always()')
    $stage.Replace('refs/heads/main', 'refs/heads/other')
)
foreach ($candidate in $rejected) {
    try { Assert-WorkflowPermissions 'deploy-staging.yml' $candidate }
    catch { continue }
    throw 'An unsafe staging workflow passed the permission guard.'
}
$ci = Get-Content "$root/.github/workflows/ci.yml" -Raw
$oidc = Get-Content "$root/.github/workflows/verify-azure-oidc.yml" -Raw
$unsafeOidc = @(
    $oidc.Replace('workflow_dispatch:', 'pull_request:')
    $oidc.Replace('workflow_dispatch:', "workflow_dispatch:`n  push:")
    $oidc.Replace('permissions: {}', "permissions:`n  contents: read")
    $oidc.Replace('contents: read', 'contents: write')
    $oidc.Replace('environment: staging', 'environment: registry-publication')
    $oidc.Replace('az account get-access-token', 'az group delete')
    $oidc.Replace('allow-no-subscriptions: true', 'allow-no-subscriptions: false')
    $oidc.Replace('allow-no-subscriptions: true', 'subscription-id: ${{ vars.AZURE_SUBSCRIPTION_ID }}')
    $oidc.Replace('--query expiresOn', '--query accessToken')
    $oidc.Replace('# v3.1.1', '# v3.1.0')
    "$oidc`n      - run: az account show"
)
foreach ($candidate in $unsafeOidc) {
    try { Assert-WorkflowPermissions 'verify-azure-oidc.yml' $candidate }
    catch { continue }
    throw 'An altered Azure OIDC verification workflow passed the policy guard.'
}
foreach ($grant in 'id-token: write', 'contents: write', 'uses: Azure/login@main') {
    try { Assert-WorkflowPermissions 'ci.yml' "$ci`n    $grant" }
    catch { continue }
    throw 'A test workflow passed the guard with a privileged grant or Azure login.'
}
Write-Host 'Secret placeholders, development realm, Container Apps bindings and workflow permissions passed.'
