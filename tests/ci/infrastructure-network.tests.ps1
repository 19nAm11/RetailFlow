#requires -Version 7.3
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$dir = New-Item -ItemType Directory "$root/TestResults/network-policy-$([guid]::NewGuid().ToString('N'))"
$settings = Join-Path $dir.FullName 'synthetic.env'
try {
    # Use disposable values for configuration rendering. No service is started.
    @(
        'POSTGRES_PASSWORD=fictional-config-only'
        'RABBITMQ_DEFAULT_PASS=fictional-config-only'
        'KC_HTTPS_KEY_STORE_PASSWORD=fictional-config-only'
        'KC_BOOTSTRAP_ADMIN_PASSWORD=fictional-config-only'
        "RETAILFLOW_LOCAL_AUTH_DIR=$($dir.FullName.Replace('\','/'))"
    ) | Set-Content -LiteralPath $settings
    $composeArgs = @('compose', '-p', 'retailflow-network-policy', '--env-file', $settings,
        '-f', "$root/compose.yaml", '-f', "$root/compose.local-auth.yaml", '--profile', 'dev', '--profile', 'redis')
    $configuration = docker @composeArgs config --format json | ConvertFrom-Json -AsHashtable
    foreach ($service in 'postgres','rabbitmq','redis','mailpit','keycloak') {
        $definition = $configuration.services[$service]
        if (!$definition -or !$definition.ports.Count -or
            @($definition.ports | Where-Object { $_.host_ip -ne '127.0.0.1' }).Count -or
            $definition.privileged -or $definition.network_mode -eq 'host') {
            throw "Unexpected network or privilege exposure for $service."
        }
    }
    $expected = @{ postgres = 'postgres-local'; rabbitmq = 'broker-local'; redis = 'redis-local' }
    foreach ($service in $expected.Keys) {
        $networks = $configuration.services[$service].networks.Keys
        if ($networks.Count -ne 1 -or $expected[$service] -notin $networks) {
            throw "Unexpected network for $service."
        }
        foreach ($other in $configuration.services.Keys | Where-Object { $_ -ne $service }) {
            if ($expected[$service] -in $configuration.services[$other].networks.Keys) {
                throw "$service shares its development network with $other."
            }
        }
    }
    $postgresVolumes = @($configuration.services.postgres.volumes | Where-Object {
        $_.target -eq '/var/lib/postgresql'
    })
    if ($postgresVolumes.Count -ne 1 -or $postgresVolumes[0].type -ne 'volume' -or
        $postgresVolumes[0].source -ne 'postgres-alpine-data' -or $configuration.volumes.ContainsKey('postgres-data')) {
        throw 'The Alpine cluster must use its own named volume.'
    }
    Write-Host 'Five Compose services bind only to loopback and infrastructure networks are isolated.'
} finally {
    Remove-Item -LiteralPath $settings -ErrorAction SilentlyContinue
}
