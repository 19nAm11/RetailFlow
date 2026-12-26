#requires -Version 7.3
# Exercise the deployment script's ordering and failure gates without Azure credentials or resources.
$ErrorActionPreference = 'Stop'
$subscription = [guid]'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'
$registry = 'rfstage.azurecr.io'
$scope = "/subscriptions/$subscription/resourceGroups/rg-retailflow-staging/providers/Microsoft.App"
$identityScope = "/subscriptions/$subscription/resourceGroups/rg-retailflow-staging/providers/Microsoft.ManagedIdentity/userAssignedIdentities"
$environment = "$scope/managedEnvironments/rf-demo-aca"
$images = @{
    SubscriptionId = $subscription; RegistryHost = $registry
    ApiImage = "$registry/retailflow-api@sha256:" + ('a' * 64)
    WorkerImage = "$registry/retailflow-worker@sha256:" + ('b' * 64)
    MigrationImage = "$registry/retailflow-migration@sha256:" + ('c' * 64)
    SmokeImage = "$registry/retailflow-staging-smoke@sha256:" + ('d' * 64)
}
$previous = @{
    api = "$registry/retailflow-api@sha256:" + ('e' * 64)
    worker = "$registry/retailflow-worker@sha256:" + ('f' * 64)
}
$publishedApi = $images.ApiImage
$publishedWorker = $images.WorkerImage
$migrationHistory = @('20261218080000_BaselineFixture','20261220080000_ExpandedFixture')
$ingress = @{ external = $true; transport = 'tcp'; targetPort = 8080; exposedPort = 8443 }
$postgres = 'stage-fixture.postgres.database.azure.com'
$issuer = 'https://stage.example.com/'
$audience = 'retailflow-stage'
$publisher = Join-Path $PSScriptRoot '../../scripts/deploy-staging.ps1'

function New-State {
    @{
        mutations = [Collections.Generic.List[string]]::new()
        resources = @{}; executions = @{}; invalidNetwork = $false; activeJob = $false
        publicNetwork = $false
        failMigration = $false; failApi = $false; failSmoke = $false; wrongExecutionImage = $false
        wrongRegistryDigest = $false; schemaChecks = 0; schemaDriftsAt = 0
    }
}

function New-Resource([string]$Name, [string]$Type, [string]$ContainerName) {
    $id = "$scope/$Type/rf-demo-$Name"
    $identity = "$identityScope/rf-demo-$Name"
    $resource = @{
        id = $id; name = "rf-demo-$Name"; tags = @{ environment = 'staging' }
        identity = @{ type = 'UserAssigned'; userAssignedIdentities = @{ $identity = @{} } }
        properties = @{
            environmentId = $environment
            configuration = @{}
            template = @{ containers = @(@{ name = $ContainerName; image = $previous[$ContainerName]; env = @(@{ name = 'PASSWORD'; secretRef = 'fixture-reference' }) }) }
        }
    }
    if ($Type -eq 'jobs') {
        $resource.properties.configuration = @{
            triggerType = 'Manual'; replicaRetryLimit = 0
            manualTriggerConfig = @{ parallelism = 1; replicaCompletionCount = 1 }
        }
        $resource.properties.template.containers[0].env += @(
            @{ name = 'PGHOST'; value = $postgres }
            @{ name = 'PGPORT'; value = '5432' }
            @{ name = 'PGDATABASE'; value = 'retailflow' }
            @{ name = 'PGUSER'; value = if ($Name -eq 'migration') { 'retailflow_migrator' } else { 'retailflow_smoke' } }
            @{ name = 'PGSSLMODE'; value = 'verify-full' }
            @{ name = 'PGSSLROOTCERT'; value = 'system' }
        )
        if ($Name -eq 'staging-smoke') {
            $resource.properties.template.containers[0].env += @(
                @{ name = 'SMOKE_ENVIRONMENT'; value = 'staging' }
                @{ name = 'SMOKE_AUTH_ISSUER'; value = $issuer }
                @{ name = 'SMOKE_AUTH_AUDIENCE'; value = $audience }
            )
        }
    } else {
        $resource.properties.template.containers[0].env += @(
            @{ name = 'Deployment__Profile'; value = 'staging' }
            @{ name = 'Deployment__PostgresHost'; value = $postgres }
        )
        $resource.properties.configuration.activeRevisionsMode = 'Single'
        if ($Name -eq 'api') {
            $resource.properties.configuration.ingress = $ingress
            $resource.properties.template.containers[0].probes = @(
                @{ type = 'Readiness'; httpGet = @{ scheme = 'HTTPS'; port = 8081; path = '/health/ready' } }
                @{ type = 'Liveness'; httpGet = @{ scheme = 'HTTPS'; port = 8081; path = '/health/live' } }
                @{ type = 'Startup'; httpGet = @{ scheme = 'HTTPS'; port = 8081; path = '/health/live' } }
            )
            $resource.properties.template.containers[0].env += @(
                @{ name = 'Authentication__Authority'; value = $issuer }
                @{ name = 'ASPNETCORE_HTTPS_PORTS'; value = '8080;8081' }
                @{ name = 'ASPNETCORE_HTTP_PORTS'; value = '' }
                @{ name = 'Authentication__Audience'; value = $audience }
            )
        }
        $resource.properties.latestRevisionName = "rf-demo-$Name--previous"
        $resource.properties.latestReadyRevisionName = "rf-demo-$Name--previous"
    }
    $resource.properties.configuration.identitySettings = @(@{ identity = $identity; lifecycle = 'None' })
    $resource.properties.configuration.registries = @(@{ server = $registry; identity = $identity })
    $secretBindings = @{
        api = @('Database__ConnectionString')
        worker = @('Database__ConnectionString', 'Messaging__ConnectionUri')
        migration = @('PGPASSWORD')
        'staging-smoke' = @('PGPASSWORD', 'SMOKE_CLIENT_SECRET')
    }
    foreach ($bindingName in $secretBindings[$Name]) {
        $resource.properties.template.containers[0].env += @{ name = $bindingName; secretRef = 'fixture-reference' }
    }
    $state.resources[$id] = $resource
}

function Reset-Fixture {
    $script:state = New-State
    New-Resource api containerApps api
    New-Resource worker containerApps worker
    New-Resource migration jobs migration
    New-Resource staging-smoke jobs smoke
}

function az {
    $options = @{}
    for ($index = 0; $index -lt $args.Count - 1; $index++) {
        if ($args[$index] -like '--*') { $options[$args[$index]] = $args[$index + 1] }
    }
    if (($args | Select-Object -First 3) -join ' ' -ceq 'acr repository show') {
        $reference = $options['--image']
        if ($options['--name'] -ne 'rfstage' -or $options['--subscription'] -ne $subscription -or
            $reference -cnotmatch '^retailflow-(api|worker|staging-smoke)@sha256:[0-9a-f]{64}$') {
            throw 'Unexpected registry target for rollback.'
        }
        if ($state.wrongRegistryDigest) { 'sha256:' + ('0' * 64) } else { ($reference -split '@')[1] }
        return
    }
    if (($args | Select-Object -First 3) -join ' ' -ceq 'containerapp job start') {
        $job = $state.resources[$options['--ids']]
        $template = Get-Content -LiteralPath $options['--yaml'] -Raw | ConvertFrom-Json
        if (!$job -or $template.containers[0].env[0].secretRef -cne 'fixture-reference') { throw 'Job template did not preserve its binding.' }
        $name = $job.name
        $state.mutations.Add("start $name")
        $execution = "$name-0001"
        $jobFailed = ($name -eq 'rf-demo-migration' -and $state.failMigration) -or ($name -eq 'rf-demo-staging-smoke' -and $state.failSmoke)
        if ($state.wrongExecutionImage) { $template.containers[0].image = $previous.api }
        $state.executions["$($job.id)/executions/$execution"] = @{
            properties = @{ status = if ($jobFailed) { 'Failed' } else { 'Succeeded' }; template = $template }
        }
        @{ name = $execution } | ConvertTo-Json -Compress
        return
    }

    $path = ([uri]$options['--url']).AbsolutePath
    if ($args[0] -ne 'rest' -or !$path.StartsWith($scope, [StringComparison]::Ordinal)) { throw 'Unexpected Azure command or target.' }
    if ($options['--method'] -eq 'PATCH') {
        $app = $state.resources[$path]
        if (!$app -or $path -notlike '*/containerApps/*') { throw 'Expected to patch an existing app.' }
        $state.mutations.Add("patch $($app.name)")
        $patch = Get-Content -LiteralPath $options['--body'].Substring(1) -Raw | ConvertFrom-Json
        if ($patch.properties.template.containers[0].env[0].secretRef -cne 'fixture-reference') { throw 'App template did not preserve its binding.' }
        $app.properties.template = $patch.properties.template
        if ($app.name -eq 'rf-demo-api' -and $state.failApi) {
            $app.properties.provisioningState = 'Failed'
            $app.properties.latestRevisionName = "$($app.name)--failed"
        } else {
            $app.properties.latestRevisionName = "$($app.name)--candidate"
            $app.properties.latestReadyRevisionName = $app.properties.latestRevisionName
        }
        return
    }
    if ($path -eq $environment) {
        @{
            id = $path; tags = @{ environment = 'staging' }
            properties = @{
                publicNetworkAccess = if ($state.publicNetwork) { 'Enabled' } else { 'Disabled' }
                vnetConfiguration = @{ internal = !$state.invalidNetwork }
            }
        } | ConvertTo-Json -Compress -Depth 8
    } elseif ($path.EndsWith('/executions')) {
        $page = @{ value = @(if ($state.activeJob) { @{ properties = @{ status = 'Running' } } }) }
        if ($state.moreHistory) {
            if ($options['--url'] -match 'page=2') { $page.value = @(@{properties=@{status='Running'}}) }
            else { $page.nextLink = "https://management.azure.com${path}?page=2" }
        }
        if ($state.invalidHistory) { $page.nextLink = "https://example.invalid${path}?page=2" }
        $page | ConvertTo-Json -Compress -Depth 8
    } elseif ($state.executions.ContainsKey($path)) {
        $state.executions[$path] | ConvertTo-Json -Compress -Depth 12
    } elseif ($path -match '^(.*)/revisions/[^/]+$') {
        @{ properties = @{ active = $true; healthState = 'Healthy'; template = $state.resources[$Matches[1]].properties.template } } |
            ConvertTo-Json -Compress -Depth 12
    } elseif ($state.resources.ContainsKey($path)) {
        $state.resources[$path] | ConvertTo-Json -Compress -Depth 12
    } else {
        throw "Unexpected ARM read $path."
    }
}

function psql {
    $query = Get-Content -LiteralPath $args[-1] -Raw
    if ($args[0] -cne "host=$postgres port=5432 dbname=retailflow sslmode=verify-full sslrootcert=system connect_timeout=5" -or
        'rollback_observer' -notin $args -or '-qAtw' -notin $args -or 'ON_ERROR_STOP=1' -notin $args -or $query -notmatch 'BEGIN READ ONLY' -or
        $query -notmatch 'pg_try_advisory_xact_lock\(1764036712, 182\)' -or
        $query -notmatch 'SELECT "MigrationId" FROM retailflow\.__ef_migrations_history') {
        throw 'Unexpected schema check during rollback.'
    }
    $state.schemaChecks++
    if ($state.schemaDriftsAt -gt 0 -and $state.schemaChecks -ge $state.schemaDriftsAt) { return $migrationHistory[0] }
    $migrationHistory
}

function Assert-Mutations([string]$Expected) {
    if (($state.mutations -join ';') -cne $Expected) { throw "Unexpected mutations: $($state.mutations -join ';')" }
}

function Assert-Refused([string]$ErrorText, [string]$ExpectedMutations) {
    try { & $publisher @images; throw 'Deployment unexpectedly succeeded.' }
    catch { if ($_.Exception.Message -notlike "*$ErrorText*") { throw } }
    Assert-Mutations $ExpectedMutations
}

$release = 'start rf-demo-migration;patch rf-demo-worker;patch rf-demo-api;start rf-demo-staging-smoke'
Reset-Fixture
& $publisher -SubscriptionId $subscription -RegistryHost $registry -InspectOnly
Assert-Mutations ''
$state.resources["$scope/containerApps/rf-demo-worker"].properties.latestRevisionName = 'pending'
try {
    & $publisher -SubscriptionId $subscription -RegistryHost $registry -InspectOnly
    throw 'Unexpected success for an incomplete rollout.'
} catch { if ($_.Exception.Message -notlike '*still rolling out*') { throw } }
Assert-Mutations ''
foreach ($key in 'PGSSLMODE', 'PGUSER', 'PGDATABASE') {
    Reset-Fixture
    ($state.resources["$scope/jobs/rf-demo-migration"].properties.template.containers[0].env |
        Where-Object name -eq $key).value = 'drifted'
    Assert-Refused 'database role' ''
}
Reset-Fixture
$state.resources["$scope/containerApps/rf-demo-api"].properties.template.containers[0].probes[1].httpGet.scheme = 'HTTP'
Assert-Refused 'HTTPS platform liveness' ''
Reset-Fixture
$state.resources["$scope/containerApps/rf-demo-api"].properties.template.containers[0].env += @{ name = 'Deployment__IngressProxyCidrs'; value = '10.10.0.2/32' }
Assert-Refused 'direct TLS' ''
Reset-Fixture
& $publisher @images
Assert-Mutations $release
$state.mutations.Clear()
& $publisher @images
Assert-Mutations 'start rf-demo-migration;start rf-demo-staging-smoke'

Reset-Fixture
$state.failMigration = $true
Assert-Refused 'ended in Failed' 'start rf-demo-migration'

Reset-Fixture
$state.wrongExecutionImage = $true
Assert-Refused 'image mismatch' 'start rf-demo-migration'

Reset-Fixture
$state.failApi = $true
Assert-Refused 'Revision provisioning failed' 'start rf-demo-migration;patch rf-demo-worker;patch rf-demo-api'

Reset-Fixture
$state.failSmoke = $true
Assert-Refused 'ended in Failed' $release

Reset-Fixture
$state.activeJob = $true
Assert-Refused 'execution history' ''

Reset-Fixture
$state.moreHistory = $true
Assert-Refused 'execution history' ''

Reset-Fixture
$state.invalidHistory = $true
Assert-Refused 'unexpected staging execution history continuation' ''

# The interactive smoke must reject drift before resolving a hostname or asking for a token.
& {
    function az {
        if ($args[1] -eq 'env') {
            return @{ id=$environment; tags=@{environment='staging'}; properties=@{
                vnetConfiguration=@{internal=$true}
                publicNetworkAccess=if ($case -eq 'public') {'Enabled'} else {'Disabled'}
            }} | ConvertTo-Json -Depth 6
        }
        $config = $ingress.Clone()
        if ($case -eq 'port') { $config.additionalPortMappings=@(@{targetPort=8081}) }
        @{ id=if ($case -eq 'identity') {'wrong'} else {"$scope/containerApps/rf-demo-api"}
            tags=@{environment='staging'}
            properties=@{ environmentId=$environment; configuration=@{ingress=$config} }
        } | ConvertTo-Json -Depth 6
    }
    foreach ($case in 'public','port','identity') {
        try {
            & "$PSScriptRoot/../../scripts/test-staging-smoke.ps1" -SubscriptionId $subscription -ApiHostname api.example.invalid `
                -StoreId ([guid]::NewGuid()) -OtherStoreId ([guid]::NewGuid()) -ProductId ([guid]::NewGuid()) -SubmissionId ([guid]::NewGuid())
            throw 'Unexpected approval for staging smoke.'
        } catch { if ($_.Exception.Message -notlike '*private staging API contract*') { throw } }
    }
}

Reset-Fixture
$state.invalidNetwork = $true
Assert-Refused 'must be internal' ''

Reset-Fixture
$state.publicNetwork = $true
Assert-Refused 'public access disabled' ''

Reset-Fixture
$apiIngress = $state.resources["$scope/containerApps/rf-demo-api"].properties.configuration.ingress.Clone()
$apiIngress.additionalPortMappings = @(@{ external = $true; targetPort = 8081; exposedPort = 8081 })
$state.resources["$scope/containerApps/rf-demo-api"].properties.configuration.ingress = $apiIngress
Assert-Refused 'approved ingress' ''

Reset-Fixture
$state.resources["$scope/containerApps/rf-demo-worker"].properties.configuration.identitySettings[0].lifecycle = 'All'
Assert-Refused 'platform-only managed identity' ''

Reset-Fixture
$binding = $state.resources["$scope/jobs/rf-demo-staging-smoke"].properties.template.containers[0].env |
    Where-Object { $_.name -eq 'SMOKE_CLIENT_SECRET' }
$binding.value = 'test-canary'
Assert-Refused 'requires a secret reference for SMOKE_CLIENT_SECRET' ''

Reset-Fixture
$state.resources["$scope/containerApps/rf-demo-api"].properties.template.containers[0].probes = @()
Assert-Refused 'HTTPS platform readiness probe' ''

Reset-Fixture
$binding = $state.resources["$scope/jobs/rf-demo-staging-smoke"].properties.template.containers[0].env |
    Where-Object { $_.name -eq 'SMOKE_AUTH_AUDIENCE' }
$binding.value = 'retailflow-demo'
Assert-Refused 'issuer or audience' ''

Reset-Fixture
$binding = $state.resources["$scope/jobs/rf-demo-migration"].properties.template.containers[0].env |
    Where-Object { $_.name -eq 'PGHOST' }
$binding.value = 'other-fixture.postgres.database.azure.com'
Assert-Refused 'profile and PostgreSQL host' ''

Reset-Fixture
$images.ApiImage = 'unexpected.azurecr.io/retailflow-api:latest'
Assert-Refused 'Invalid immutable staging image' ''
'Staging deployment ordering, repeat rollout and failure gates passed.'

$images.ApiImage = $publishedApi
$planFile = New-TemporaryFile
$plan = @{
    changeRecord = 'STAG-188'
    postgresHost = $postgres
    migrationHistory = $migrationHistory
    observedApiImage = $publishedApi
    observedWorkerImage = $publishedWorker
    targetApiImage = $previous.api
    targetWorkerImage = $previous.worker
}
$rollbackOptions = @{
    SubscriptionId = $subscription; RegistryHost = $registry; SmokeImage = $images.SmokeImage
    RollbackPlan = $planFile.FullName; DatabaseObserver = 'rollback_observer'
}

function Reset-RollbackFixture {
    Reset-Fixture
    $state.resources["$scope/containerApps/rf-demo-api"].properties.template.containers[0].image = $publishedApi
    $state.resources["$scope/containerApps/rf-demo-worker"].properties.template.containers[0].image = $publishedWorker
    $plan | ConvertTo-Json | Set-Content -LiteralPath $planFile.FullName
}

function Assert-RollbackRefused([string]$ErrorText, [string]$ExpectedMutations = '') {
    try { & $publisher @rollbackOptions; throw 'Rollback unexpectedly succeeded.' }
    catch { if ($_.Exception.Message -notlike "*$ErrorText*") { throw } }
    Assert-Mutations $ExpectedMutations
}

try {
    Reset-RollbackFixture
    & $publisher @rollbackOptions -Preview
    Assert-Mutations ''
    & $publisher @rollbackOptions
    Assert-Mutations 'patch rf-demo-worker;patch rf-demo-api;start rf-demo-staging-smoke'
    if ($state.schemaChecks -ne 5 -or
        $state.resources["$scope/containerApps/rf-demo-api"].properties.template.containers[0].image -ne $previous.api -or
        $state.resources["$scope/containerApps/rf-demo-worker"].properties.template.containers[0].image -ne $previous.worker) {
        throw 'Rollback did not restore the two approved digests and verify schema before and after.'
    }

    $state.mutations.Clear()
    & $publisher @rollbackOptions
    Assert-Mutations 'start rf-demo-staging-smoke'

    Reset-RollbackFixture
    $state.schemaDriftsAt = 1
    Assert-RollbackRefused 'migration history does not match'

    Reset-RollbackFixture
    $state.schemaDriftsAt = 2
    Assert-RollbackRefused 'migration history does not match' 'patch rf-demo-worker'

    Reset-RollbackFixture
    $state.wrongRegistryDigest = $true
    Assert-RollbackRefused 'Registry did not return the reviewed digest'

    Reset-RollbackFixture
    $state.resources["$scope/containerApps/rf-demo-api"].properties.template.containers[0].image = "$registry/retailflow-api@sha256:" + ('9' * 64)
    Assert-RollbackRefused 'image outside the reviewed rollback plan'

    Reset-RollbackFixture
    $state.activeJob = $true
    Assert-RollbackRefused 'execution history'

    Reset-RollbackFixture
    $state.failApi = $true
    Assert-RollbackRefused 'Revision provisioning failed' 'patch rf-demo-worker;patch rf-demo-api'

    Reset-RollbackFixture
    $plan.targetWorkerImage = "$registry/retailflow-worker:latest"
    $plan | ConvertTo-Json | Set-Content -LiteralPath $planFile.FullName
    Assert-RollbackRefused 'Invalid immutable staging image for worker'

    'Application-only rollback tests passed for preview, digest restoration, repeat, schema drift, unavailable images, stale plans and partial failure.'
} finally {
    Remove-Item -LiteralPath $planFile.FullName -Force
}
