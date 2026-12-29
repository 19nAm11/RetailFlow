#requires -Version 7.3
param([string]$Bicep = 'bicep')

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$directory = Join-Path $PSScriptRoot '../../deploy/azure/database-init'
function Compile-Template([string]$Name) {
    & $Bicep build (Join-Path $directory "$Name.bicep") --stdout | Out-String | ConvertFrom-Json -AsHashtable -Depth 80
}

$access = Compile-Template access
$pe = $access.resources | Where-Object type -ceq 'Microsoft.Network/privateEndpoints'
$dns = $access.resources | Where-Object type -ceq 'Microsoft.Network/privateEndpoints/privateDnsZoneGroups'
$grants = @($access.resources | Where-Object type -ceq 'Microsoft.Authorization/roleAssignments')
$module = $access.resources | Where-Object type -ceq 'Microsoft.Resources/deployments'
$secretGrants = @($module.properties.template.resources)
if (!$pe -or $pe.properties.subnet.id -notmatch 'private-endpoints' -or
    ($pe.properties.privateLinkServiceConnections.properties.groupIds -join ',') -cne 'vault' -or
    $pe.properties.privateLinkServiceConnections[0].properties.privateLinkServiceId -notmatch 'rfstgbootb89b449d|reference\(' -or
    @($dns.properties.privateDnsZoneConfigs).Count -ne 1 -or
    $dns.properties.privateDnsZoneConfigs[0].properties.privateDnsZoneId -notmatch 'privatelink\.vaultcore\.azure\.net' -or
    ($access.resources.type | Where-Object { $_ -notin 'Microsoft.Network/privateEndpoints','Microsoft.Network/privateEndpoints/privateDnsZoneGroups',
            'Microsoft.ManagedIdentity/userAssignedIdentities','Microsoft.Authorization/roleAssignments','Microsoft.Resources/deployments' })) {
    throw 'Bootstrap access must reuse the subnet, vault and DNS zone without redeploying existing infrastructure.'
}
if ($grants.Count -ne 1 -or $grants[0].scope -notmatch 'Microsoft.ContainerRegistry/registries' -or
    $access.variables.acrPull -notmatch '7f951dda-4ed3-4680-a7ca-43fe172d538d' -or
    $grants[0].properties.roleDefinitionId -cne "[variables('acrPull')]" -or
    $secretGrants.Count -ne 1 -or $secretGrants[0].type -cne 'Microsoft.Authorization/roleAssignments' -or
    $secretGrants[0].scope -notmatch 'Microsoft.KeyVault/vaults/secrets.+retailflow-staging-postgres-bootstrap' -or
    $module.properties.template.variables.secretsUser -notmatch '4633458b-17de-408a-b874-0445c86b69e6' -or
    $secretGrants[0].properties.roleDefinitionId -cne "[variables('secretsUser')]") {
    throw 'Bootstrap grants must be restricted to AcrPull and the single bootstrap secret.'
}

$job = Compile-Template job
$created = @($job.resources.Values | Where-Object { !$_.existing })
if ($created.Count -ne 1) { throw 'The initialization template must create only the dedicated Job.' }
$resource = $created[0]
$props = $resource.properties
$config = $props.configuration
$binding = $config.secrets[0]
$container = $props.template.containers[0]
$password = @($container.env | Where-Object name -CEQ 'PGPASSWORD')
$identity = $binding.identity
if ($resource.type -cne 'Microsoft.App/jobs' -or $resource.name -cne 'rf-staging-db-init' -or
    $props.environmentId -notmatch 'westus3.+publicNetworkAccess.+Disabled.+internal.+rf-demo-aca' -or
    $config.triggerType -cne 'Manual' -or $config.replicaTimeout -ne 120 -or $config.replicaRetryLimit -ne 0 -or
    $config.manualTriggerConfig.parallelism -ne 1 -or $config.manualTriggerConfig.replicaCompletionCount -ne 1 -or
    $config.ingress -or $config.scheduleTriggerConfig -or $config.eventTriggerConfig -or
    $props.template.containers.Count -ne 1 -or $props.template.initContainers -or
    $container.command -or $container.args -or $container.resources.cpu -cne "[json('0.25')]" -or $container.resources.memory -cne '0.5Gi' -or
    $config.secrets.Count -ne 1 -or $binding.value -or $binding.keyVaultUrl -notmatch 'retailflow-staging-postgres-bootstrap/.*version' -or
    $identity -notmatch 'rf-demo-db-init' -or $resource.identity.type -cne 'UserAssigned' -or
    $config.identitySettings.Count -ne 1 -or $config.identitySettings[0].identity -cne $identity -or
    $config.identitySettings[0].lifecycle -cne 'None' -or $config.registries.Count -ne 1 -or $config.registries[0].identity -cne $identity -or
    $config.registries[0].server -cne 'rfdemockmuhabte5aqa.azurecr.io' -or
    $job.variables.image -notmatch 'rfdemockmuhabte5aqa\.azurecr\.io/retailflow-db-init@sha256:' -or
    $password.Count -ne 1 -or $password[0].secretRef -cne $binding.name -or $password[0].Contains('value')) {
    throw 'Incorrect bootstrap Job contract, credential binding or isolation.'
}
$expected = @{
    PGHOST='rf-demo-pg-ckmuhabte5aqa.postgres.database.azure.com'; PGPORT='5432'; PGDATABASE='retailflow'
    PGUSER='rf_pg_operator'; PGSSLMODE='verify-full'; PGSSLROOTCERT='system'
}
if ($container.env.Count -ne ($expected.Count + 1)) { throw 'Unreviewed initialization environment setting.' }
foreach ($key in $expected.Keys) {
    $entry = @($container.env | Where-Object name -CEQ $key)
    if ($entry.Count -ne 1 -or $entry[0].value -cne $expected[$key] -or $entry[0].secretRef) {
        throw "Incorrect database init environment setting $key."
    }
}
'Compiled database init templates preserve manual execution, private DNS reuse, scoped access and versioned credential binding.'
