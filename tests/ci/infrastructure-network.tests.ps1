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
    if ($configuration.services.collector -or $configuration.services.dashboard) {
        throw 'Telemetry services must be absent without the observability profile.'
    }
    $enabled = docker @composeArgs --profile observability config --format json | ConvertFrom-Json -AsHashtable
    $ports = @{ collector = 4318; dashboard = 18888 }
    foreach ($name in $ports.Keys) {
        $serviceConfig = $enabled.services[$name]
        $port = $serviceConfig.ports
        if ($serviceConfig.profiles.Count -ne 1 -or $serviceConfig.profiles[0] -ne 'observability' -or
            $port.Count -ne 1 -or $port[0].host_ip -ne '127.0.0.1' -or [int]$port[0].target -ne $ports[$name] -or
            [int]$port[0].published -ne $ports[$name] -or $serviceConfig.networks.Count -ne 1 -or
            !$serviceConfig.networks.ContainsKey('observability-local') -or !$serviceConfig.read_only -or
            $serviceConfig.privileged -or $serviceConfig.network_mode -or $serviceConfig.user -notmatch '^[1-9][0-9]*:[1-9][0-9]*$' -or
            'ALL' -notin $serviceConfig.cap_drop) {
            throw "Unexpected port, network, image or privilege for $name."
        }
    }
    if ($enabled.services.dashboard.image -cnotmatch '@sha256:[a-f0-9]{64}$' -or
        $enabled.services.collector.image -or
        (Resolve-Path $enabled.services.collector.build.context).Path -ne (Resolve-Path "$root/deploy/observability").Path) {
        throw 'Expected the pinned dashboard and local Collector build.'
    }
    foreach ($name in $configuration.services.Keys) {
        if ($enabled.services[$name].networks.ContainsKey('observability-local') -or
            $enabled.services[$name].depends_on.collector -or $enabled.services[$name].depends_on.dashboard) {
            throw "Unexpected telemetry dependency on $name."
        }
    }
    $mount = $enabled.services.collector.volumes
    if ($mount.Count -ne 1 -or !$mount[0].read_only -or $mount[0].type -ne 'bind' -or
        $mount[0].target -ne '/etc/otelcol/retailflow.yaml' -or $enabled.services.dashboard.volumes.Count -or
        $enabled.services.dashboard.environment.DASHBOARD__FRONTEND__AUTHMODE -cne 'BrowserToken') {
        throw 'Expected only the read-only collector configuration and an authenticated dashboard.'
    }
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
    Write-Host 'Default services stay independent. All seven profiled services bind only to loopback on dedicated networks.'
} finally {
    Remove-Item -LiteralPath $settings -ErrorAction SilentlyContinue
}
