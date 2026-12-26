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
        "RETAILFLOW_BACKEND_STATE=$($dir.FullName.Replace('\','/'))"
        'POSTGRES_API_PASSWORD=fictional-api-config-only'
        'POSTGRES_WORKER_PASSWORD=fictional-worker-config-only'
        'POSTGRES_MIGRATOR_PASSWORD=fictional-migrator-config-only'
        'RABBITMQ_WORKER_PASSWORD=fictional-amqp-config-only'
        'RETAILFLOW_BACKEND_TLS_PASSWORD=fictional-tls-config-only'
        'RETAILFLOW_BACKEND_TRACES=https://collector:4318/v1/traces'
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

    $backend = docker compose -p retailflow-backend-network-policy --env-file $settings `
        -f "$root/compose.yaml" -f "$root/compose.backend.yaml" --profile dev --profile redis --profile observability `
        config --format json | ConvertFrom-Json -AsHashtable
    foreach ($name in 'postgres','rabbitmq','redis','collector','worker','database-init','broker-init') {
        if (!$backend.services[$name] -or $backend.services[$name].ports) { throw "Unexpected backend port for $name." }
    }
    foreach ($name in 'api','dashboard') {
        $port = $backend.services[$name].ports
        if ($port.Count -ne 1 -or $port[0].host_ip -cne '127.0.0.1') { throw "Expected only a loopback port for $name." }
    }
    foreach ($name in 'broker-local','redis-local','telemetry-intake') {
        if (!$backend.networks[$name].internal) { throw "Expected internal backend bridge $name." }
    }
    $api = $backend.services.api
    $worker = $backend.services.worker
    if ($api.networks.ContainsKey('broker-local') -or $worker.networks.ContainsKey('redis-local') -or
        $backend.services.dashboard.networks.ContainsKey('telemetry-intake') -or
        $api.networks.'postgres-local'.gw_priority -ne 1) { throw 'Backend network isolation or API gateway routing changed.' }
    if ($api.environment.Database__ConnectionString -cnotmatch '^Host=postgres;.*;Username=retailflow_api;' -or
        $worker.environment.Database__ConnectionString -cnotmatch '^Host=postgres;.*;Username=retailflow_worker;' -or
        $worker.environment.Messaging__ConnectionUri -cnotmatch '^amqp://retailflow_worker:[^@]+@rabbitmq:5672/retailflow$' -or
        $api.environment.Redis__ConnectionString -cne 'redis:6379' -or
        $api.environment.OTEL_EXPORTER_OTLP_TRACES_ENDPOINT -cne 'https://collector:4318/v1/traces') {
        throw 'Expected backend dependencies on internal DNS names and container ports.'
    }
    if ($backend.services.'database-init'.depends_on.postgres.condition -cne 'service_healthy' -or
        $backend.services.'broker-init'.depends_on.rabbitmq.condition -cne 'service_healthy' -or
        $api.depends_on.'database-init'.condition -cne 'service_completed_successfully' -or
        $worker.depends_on.'database-init'.condition -cne 'service_completed_successfully' -or
        $worker.depends_on.'broker-init'.condition -cne 'service_completed_successfully') {
        throw 'Backend dependency startup gates changed.'
    }
    foreach ($name in 'postgres','rabbitmq') {
        $volume = if ($name -eq 'postgres') { 'postgres-alpine-data' } else { 'rabbitmq-data' }
        if (!($backend.services[$name].volumes | Where-Object { $_.type -eq 'volume' -and $_.source -eq $volume })) {
            throw "Missing persistent backend volume for $name."
        }
    }
    Write-Host 'Backend service DNS, internal bridges, loopback publication, startup gates, and named volumes verified.'
} finally {
    Remove-Item -LiteralPath $settings -ErrorAction SilentlyContinue
}
