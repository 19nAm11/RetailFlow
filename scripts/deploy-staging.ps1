#requires -Version 7.3
[CmdletBinding(DefaultParameterSetName = 'Deploy')]
param(
    [Parameter(Mandatory)][guid]$SubscriptionId,
    [Parameter(Mandatory)][ValidatePattern('^[a-z0-9]+\.azurecr\.io$')][string]$RegistryHost,
    [Parameter(Mandatory, ParameterSetName = 'Deploy')][string]$ApiImage,
    [Parameter(Mandatory, ParameterSetName = 'Deploy')][string]$WorkerImage,
    [Parameter(Mandatory, ParameterSetName = 'Deploy')][string]$MigrationImage,
    [Parameter(Mandatory, ParameterSetName = 'Deploy')]
    [Parameter(Mandatory, ParameterSetName = 'Rollback')][string]$SmokeImage,
    [Parameter(Mandatory, ParameterSetName = 'Inspect')][switch]$InspectOnly,
    [Parameter(Mandatory, ParameterSetName = 'Rollback')][string]$RollbackPlan,
    [Parameter(Mandatory, ParameterSetName = 'Rollback')][ValidatePattern('^[a-z][a-z0-9_]{0,62}$')][string]$DatabaseObserver,
    [Parameter(ParameterSetName = 'Rollback')][switch]$Preview
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$resourceGroup = "/subscriptions/$SubscriptionId/resourceGroups/rg-retailflow-staging"
$group = "$resourceGroup/providers/Microsoft.App"
$environmentId = "$group/managedEnvironments/rf-demo-aca"
$apiVersion = '2025-07-01'
$terminalJobStates = @('Succeeded', 'Failed', 'Stopped', 'Canceled', 'Cancelled')
$rollback = $PSCmdlet.ParameterSetName -eq 'Rollback'

function Assert-ImageReference([string]$Component, [string]$Image) {
    if ($Image -cnotmatch "^$([regex]::Escape($RegistryHost))/retailflow-$Component@sha256:[0-9a-f]{64}$") {
        throw "Invalid immutable staging image for $Component."
    }
}

function Get-RollbackPlan {
    $plan = Get-Content -LiteralPath $RollbackPlan -Raw | ConvertFrom-Json
    if ($plan.changeRecord -isnot [string] -or $plan.changeRecord -cnotmatch '^[a-zA-Z0-9][a-zA-Z0-9._-]{0,127}$' -or
        $plan.postgresHost -isnot [string] -or $plan.postgresHost -cnotmatch '^[a-z0-9-]+\.postgres\.database\.azure\.com$' -or
        $plan.migrationHistory -isnot [array] -or !$plan.migrationHistory.Count -or
        @($plan.migrationHistory | Where-Object { $_ -isnot [string] -or $_ -cnotmatch '^[0-9]{14}_[A-Za-z0-9_]+$' }).Count) {
        throw 'The reviewed rollback plan requires a change record, staging PostgreSQL FQDN and exact applied migration history.'
    }
    $orderedHistory = [string[]]$plan.migrationHistory.Clone()
    [array]::Sort($orderedHistory, [StringComparer]::Ordinal)
    if (($orderedHistory -join ',') -cne ($plan.migrationHistory -join ',') -or
        @($orderedHistory | Sort-Object -CaseSensitive -Unique).Count -ne $orderedHistory.Length) {
        throw 'The rollback migration history must be unique and ordered.'
    }
    Assert-ImageReference api $plan.observedApiImage
    Assert-ImageReference worker $plan.observedWorkerImage
    $plan
}

function Assert-RollbackSchema($Plan) {
    $connection = "host=$($Plan.postgresHost) port=5432 dbname=retailflow sslmode=verify-full sslrootcert=system connect_timeout=5"
    $history = @(psql $connection -X -qAtw -U $DatabaseObserver -v ON_ERROR_STOP=1 `
        -f (Join-Path $PSScriptRoot 'staging-rollback-history.sql'))
    if (($history -join "`n") -cne ($Plan.migrationHistory -join "`n")) {
        throw 'Live staging migration history does not match the reviewed rollback plan. Hold the rollback.'
    }
    Write-Evidence "Verified live staging migration history ($($history.Count) migrations, last $($history[-1]))"
}

function Assert-RegistryDigest([string]$Image) {
    $reference = ($Image -split '/', 2)[1]
    $digest = az acr repository show --name ($RegistryHost -split '\.')[0] --subscription $SubscriptionId --image $reference `
        --query digest --only-show-errors -o tsv
    if ($digest -cne ($reference -split '@', 2)[1]) { throw "Registry did not return the reviewed digest for $reference." }
}

function Invoke-Arm([string]$Method, [string]$Path, $Body) {
    $options = @('--method', $Method, '--url', "https://management.azure.com${Path}?api-version=$apiVersion", '--only-show-errors', '--output', 'json')
    if ($null -eq $Body) { return az rest @options | ConvertFrom-Json -Depth 80 }

    $file = New-TemporaryFile
    try {
        $Body | ConvertTo-Json -Depth 80 -Compress | Set-Content -LiteralPath $file.FullName
        az rest @options --body "@$($file.FullName)" | ConvertFrom-Json -Depth 80
    } finally {
        Remove-Item -LiteralPath $file.FullName -Force
    }
}

function Write-Evidence([string]$Line) {
    Write-Host $Line
    if ($env:GITHUB_STEP_SUMMARY) { Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY "- $Line" }
}

function Get-Container($Resource, [string]$Name) {
    $containers = @($Resource.properties.template.containers)
    if ($containers.Count -ne 1 -or $containers[0].name -cne $Name -or $Resource.properties.template.initContainers) {
        throw "Unexpected staging container template for $Name."
    }
    $containers[0]
}

function Get-Binding($Container, [string]$Name) {
    $entry = @($Container.env | Where-Object name -CEQ $Name)
    if ($entry.Count -ne 1 -or [string]::IsNullOrWhiteSpace($entry[0].value)) {
        throw "Required staging binding $Name is missing or duplicated."
    }
    $entry[0].value
}

function Assert-WorkloadBoundary($Resource, [string]$Workload, [string]$ContainerName, [string[]]$RequiredSecrets) {
    $identity = "$resourceGroup/providers/Microsoft.ManagedIdentity/userAssignedIdentities/rf-demo-$Workload"
    $assigned = $Resource.identity.userAssignedIdentities.PSObject.Properties.Name
    $settings = @($Resource.properties.configuration.identitySettings)
    $registries = @($Resource.properties.configuration.registries)
    if ($Resource.identity.type -ne 'UserAssigned' -or @($assigned).Count -ne 1 -or $assigned -ne $identity -or
        $settings.Count -ne 1 -or $settings[0].identity -ne $identity -or $settings[0].lifecycle -ne 'None' -or
        $registries.Count -ne 1 -or $registries[0].server -cne $RegistryHost -or $registries[0].identity -ne $identity -or
        $registries[0].username -or $registries[0].passwordSecretRef) {
        throw "Staging $Workload must use its platform-only managed identity for registry access."
    }

    $container = Get-Container $Resource $ContainerName
    foreach ($name in $RequiredSecrets) {
        $binding = @($container.env | Where-Object name -CEQ $name)
        if ($binding.Count -ne 1 -or [string]::IsNullOrWhiteSpace($binding[0].secretRef) -or ![string]::IsNullOrEmpty($binding[0].value)) {
            throw "Staging $Workload requires a secret reference for $name."
        }
    }
}

function Get-StagingResource([string]$Path, [string]$ContainerName) {
    $resource = Invoke-Arm GET $Path
    $boundEnvironment = $resource.properties.environmentId ?? $resource.properties.managedEnvironmentId
    if ($resource.id -ne $Path -or $resource.tags.environment -cne 'staging' -or $boundEnvironment -ne $environmentId) {
        throw "Unexpected staging resource at $Path."
    }
    $null = Get-Container $resource $ContainerName
    $resource
}

function Test-JobAvailable($Job) {
    $config = $Job.properties.configuration
    if ($config.triggerType -ne 'Manual' -or $config.replicaRetryLimit -ne 0 -or
        $config.manualTriggerConfig.parallelism -ne 1 -or $config.manualTriggerConfig.replicaCompletionCount -ne 1) {
        throw "Expected a single-replica manual job without retries for $($Job.name)."
    }
    $path = "$($Job.id)/executions"
    $executions = Invoke-Arm GET $path
    $seen = [Collections.Generic.HashSet[string]]::new()
    while ($true) {
        if ($executions.value -isnot [array] -or
            @($executions.value | Where-Object { $_.properties.status -notin $terminalJobStates }).Count) {
            throw "Check the execution history for $($Job.name) before retrying staging."
        }
        if (!$executions.nextLink) { break }
        $next = [uri]$executions.nextLink
        if (!$next.IsAbsoluteUri -or $next.Scheme -ne 'https' -or $next.Host -ne 'management.azure.com' -or
            !$next.IsDefaultPort -or $next.UserInfo -or $next.Fragment -or $next.AbsolutePath -ne $path -or
            $seen.Count -ge 100 -or !$seen.Add($next.AbsoluteUri)) {
            throw 'Unexpected staging execution history continuation.'
        }
        $executions = az rest --method GET --url $next.AbsoluteUri --only-show-errors --output json | ConvertFrom-Json -Depth 80
    }
}

function Invoke-StagingJob($Job, [string]$ContainerName, [string]$Image) {
    $container = Get-Container $Job $ContainerName
    $container.image = $Image
    $file = New-TemporaryFile
    try {
        # JSON is valid YAML. Pass the full execution template so the job keeps its secret references and settings.
        $Job.properties.template | ConvertTo-Json -Depth 80 | Set-Content -LiteralPath $file.FullName
        $started = az containerapp job start --ids $Job.id --yaml $file.FullName --only-show-errors --output json | ConvertFrom-Json
    } finally {
        Remove-Item -LiteralPath $file.FullName -Force
    }
    if ($started.name -cnotmatch "^$([regex]::Escape($Job.name))-[a-z0-9-]+$") {
        throw "Azure did not return an execution name for $($Job.name). Check execution history before retrying."
    }
    Write-Evidence "Started $($started.name) with $Image"
    $deadline = [DateTimeOffset]::UtcNow.AddMinutes(8)
    do {
        $execution = Invoke-Arm GET "$($Job.id)/executions/$($started.name)"
        $status = $execution.properties.status
        if ($status -eq 'Succeeded') {
            if ((Get-Container $execution $ContainerName).image -cne $Image) { throw 'Job execution image mismatch.' }
            Write-Evidence "Succeeded $($started.name)"
            return
        }
        if ($status -in $terminalJobStates) { throw "Execution $($started.name) ended in $status." }
        Start-Sleep -Seconds 5
    } while ([DateTimeOffset]::UtcNow -lt $deadline)
    throw "Timed out waiting for $($started.name). Inspect that execution before retrying."
}

function Set-AppImage($App, [string]$ContainerName, [string]$Image) {
    $template = $App.properties.template
    $container = Get-Container $App $ContainerName
    if ($container.image -cne $Image) {
        $container.image = $Image
        $template | Add-Member -NotePropertyName revisionSuffix -NotePropertyValue "r-$([guid]::NewGuid().ToString('N').Substring(0,20))" -Force
        $null = Invoke-Arm PATCH $App.id @{ properties = @{ template = $template } }
    }
    $deadline = [DateTimeOffset]::UtcNow.AddMinutes(7)
    do {
        $current = Get-StagingResource $App.id $ContainerName
        $revision = $current.properties.latestRevisionName
        if ($revision -cmatch '^[a-z0-9-]+$' -and $revision -ceq $current.properties.latestReadyRevisionName -and
            (Get-Container $current $ContainerName).image -ceq $Image) {
            $state = Invoke-Arm GET "$($App.id)/revisions/$revision"
            if ($state.properties.healthState -eq 'Healthy' -and $state.properties.active -eq $true -and
                (Get-Container $state $ContainerName).image -ceq $Image) {
                Write-Evidence "Ready $revision with $Image"
                return
            }
        }
        if ($current.properties.provisioningState -eq 'Failed') { throw "Revision provisioning failed for $($App.name)." }
        Start-Sleep -Seconds 5
    } while ([DateTimeOffset]::UtcNow -lt $deadline)
    throw "Timed out waiting for a healthy revision of $($App.name)."
}

function Write-PreviousReadyImage($App, [string]$ContainerName) {
    $revision = $App.properties.latestReadyRevisionName
    if ($revision -cnotmatch '^[a-z0-9-]+$') { return }

    $ready = Invoke-Arm GET "$($App.id)/revisions/$revision"
    $image = (Get-Container $ready $ContainerName).image
    if ($image -cmatch "^$([regex]::Escape($RegistryHost))/retailflow-$ContainerName@sha256:[0-9a-f]{64}$") {
        Write-Evidence "Previous ready $revision with $image"
    }
}

if ($rollback) {
    $plan = Get-RollbackPlan
    $ApiImage = $plan.targetApiImage
    $WorkerImage = $plan.targetWorkerImage
    if ($ApiImage -ceq $plan.observedApiImage -and $WorkerImage -ceq $plan.observedWorkerImage) {
        throw 'The rollback target must change at least one application image in the reviewed plan.'
    }
}
if (!$InspectOnly) {
    $images = @{ api = $ApiImage; worker = $WorkerImage; 'staging-smoke' = $SmokeImage }
    if (!$rollback) { $images.migration = $MigrationImage }
    foreach ($component in $images.Keys) {
        Assert-ImageReference $component $images[$component]
    }
}
$environment = Invoke-Arm GET $environmentId
if ($environment.id -ne $environmentId -or $environment.tags.environment -cne 'staging' -or
    $environment.properties.vnetConfiguration.internal -ne $true -or
    $environment.properties.publicNetworkAccess -ne 'Disabled') { throw 'The staging Container Apps environment must be internal with public access disabled.' }
$api = Get-StagingResource "$group/containerApps/rf-demo-api" api
$worker = Get-StagingResource "$group/containerApps/rf-demo-worker" worker
$migration = Get-StagingResource "$group/jobs/rf-demo-migration" migration
$smoke = Get-StagingResource "$group/jobs/rf-demo-staging-smoke" smoke
$ingress = $api.properties.configuration.ingress
if ($ingress.transport -ne 'tcp' -or $ingress.external -ne $true -or $ingress.targetPort -ne 8080 -or $ingress.exposedPort -ne 8443 -or
    $ingress.additionalPortMappings -or
    $worker.properties.configuration.ingress -or $api.properties.configuration.activeRevisionsMode -ne 'Single' -or
    $worker.properties.configuration.activeRevisionsMode -ne 'Single') { throw 'The staging apps do not match the approved ingress and revision settings.' }
Assert-WorkloadBoundary $api api api @('Database__ConnectionString')
Assert-WorkloadBoundary $worker worker worker @('Database__ConnectionString', 'Messaging__ConnectionUri')
Assert-WorkloadBoundary $migration migration migration @('PGPASSWORD')
Assert-WorkloadBoundary $smoke staging-smoke smoke @('PGPASSWORD', 'SMOKE_CLIENT_SECRET')
$apiContainer = Get-Container $api api
$workerContainer = Get-Container $worker worker
$smokeContainer = Get-Container $smoke smoke
foreach ($type in 'Readiness','Liveness','Startup') {
    $probe = @($apiContainer.probes | Where-Object type -CEQ $type)
    $path = if ($type -eq 'Readiness') { '/health/ready' } else { '/health/live' }
    if ($probe.Count -ne 1 -or $probe[0].httpGet.scheme -cne 'HTTPS' -or
        $probe[0].httpGet.port -ne 8081 -or $probe[0].httpGet.path -cne $path) {
        throw "The staging API must have the HTTPS platform $($type.ToLowerInvariant()) probe on port 8081."
    }
}
if ((Get-Binding $apiContainer 'ASPNETCORE_HTTPS_PORTS') -cne '8080;8081' -or
    @($apiContainer.env | Where-Object { $_.name -in 'ASPNETCORE_HTTP_PORTS','Deployment__IngressProxyCidrs','ASPNETCORE_FORWARDEDHEADERS_ENABLED' -and ($_.value -or $_.secretRef) }).Count) {
    throw 'Staging requires direct TLS without forwarded scheme trust.'
}
foreach ($job in $migration, $smoke) {
    $isMigration = $job.id -eq $migration.id
    $user = if ($isMigration) { 'retailflow_migrator' } else { 'retailflow_smoke' }
    $container = $job.properties.template.containers[0]
    if ((Get-Binding $container 'PGUSER') -cne $user -or (Get-Binding $container 'PGDATABASE') -cne 'retailflow' -or
        (Get-Binding $container 'PGPORT') -cne '5432' -or (Get-Binding $container 'PGSSLMODE') -cne 'verify-full' -or
        (Get-Binding $container 'PGSSLROOTCERT') -cne 'system') {
        throw 'Staging job database role, target or TLS settings drifted.'
    }
}
$smokeEnvironment = Get-Binding $smokeContainer 'SMOKE_ENVIRONMENT'
$postgresHost = Get-Binding $apiContainer 'Deployment__PostgresHost'
if ($smokeEnvironment -cne 'staging' -or (Get-Binding $apiContainer 'Deployment__Profile') -cne 'staging' -or
    (Get-Binding $workerContainer 'Deployment__Profile') -cne 'staging' -or
    (Get-Binding $workerContainer 'Deployment__PostgresHost') -cne $postgresHost -or
    (Get-Binding (Get-Container $migration migration) 'PGHOST') -cne $postgresHost -or
    (Get-Binding $smokeContainer 'PGHOST') -cne $postgresHost) {
    throw 'The staging applications and jobs do not match the approved profile and PostgreSQL host.'
}
if ((Get-Binding $apiContainer 'Authentication__Authority') -cne (Get-Binding $smokeContainer 'SMOKE_AUTH_ISSUER') -or
    (Get-Binding $apiContainer 'Authentication__Audience') -cne (Get-Binding $smokeContainer 'SMOKE_AUTH_AUDIENCE')) {
    throw 'The staging API and smoke job issuer or audience does not match.'
}
Test-JobAvailable $migration
Test-JobAvailable $smoke

if ($InspectOnly) {
    foreach ($app in $api, $worker) {
        $name = $app.properties.template.containers[0].name
        $image = (Get-Container $app $name).image
        Assert-ImageReference $name $image
        $revision = $app.properties.latestRevisionName
        if ($revision -cnotmatch '^[a-z0-9-]+$' -or $revision -cne $app.properties.latestReadyRevisionName) {
            throw "Staging $name is still rolling out."
        }
        $live = Invoke-Arm GET "$($app.id)/revisions/$revision"
        if ($live.properties.active -ne $true -or $live.properties.healthState -ne 'Healthy' -or
            (Get-Container $live $name).image -cne $image) {
            throw "Staging $name is unhealthy or running a different image."
        }
        Write-Evidence "Verified $revision with $image"
    }
    Write-Evidence 'Staging configuration and revision inspection passed. No jobs started or resources updated.'
    return
}

if ($rollback) {
    if ($postgresHost -cne $plan.postgresHost) { throw 'The rollback plan targets a different PostgreSQL server.' }
    if ($apiContainer.image -cnotin @($plan.observedApiImage, $ApiImage) -or
        $workerContainer.image -cnotin @($plan.observedWorkerImage, $WorkerImage)) {
        throw 'Staging contains an image outside the reviewed rollback plan. Reconcile the release before proceeding.'
    }
    Write-Evidence "Reviewed application rollback $($plan.changeRecord) targets $ApiImage and $WorkerImage"
    Assert-RollbackSchema $plan
    foreach ($image in $images.Values) { Assert-RegistryDigest $image }
    if ($Preview) {
        Write-Evidence 'Rollback preview passed. No applications or jobs changed.'
        return
    }
} else {
    Write-PreviousReadyImage $api api
    Write-PreviousReadyImage $worker worker
    Invoke-StagingJob $migration migration $MigrationImage
}
Set-AppImage $worker worker $WorkerImage
if ($rollback) { Assert-RollbackSchema $plan }
Set-AppImage $api api $ApiImage
if ($rollback) { Assert-RollbackSchema $plan }
Invoke-StagingJob $smoke smoke $SmokeImage
if ($rollback) { Assert-RollbackSchema $plan }
