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

# The checked-in CI and performance workflows are test-only and must not obtain cloud credentials.
foreach ($workflow in Get-ChildItem "$root/.github/workflows" -File -Include '*.yml','*.yaml' -Recurse) {
    $yaml = Get-Content $workflow.FullName -Raw
    if ($yaml -notmatch '(?m)^permissions:\s*\r?\n  contents: read\s*$' -or
        $yaml -match '(?mi)^\s*(id-token|[\w-]+):\s*write(?:-all)?\s*(?:#.*)?$|azure/login@|pull_request_target:') {
        throw "Unexpected privileged CI configuration in $($workflow.Name)"
    }
}
Write-Host 'Secret placeholders, development realm and Container Apps bindings passed.'
