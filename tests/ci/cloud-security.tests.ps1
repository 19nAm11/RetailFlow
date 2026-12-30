#requires -Version 7.3
param([string]$Bicep = 'bicep')

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$templates = Join-Path $PSScriptRoot '../../deploy/azure'

function Build-Template([string]$Name) {
    (& $Bicep build (Join-Path $templates "$Name.bicep") --stdout | Out-String) | ConvertFrom-Json -AsHashtable -Depth 100
}

$foundation = Build-Template foundation
$vault = $foundation.resources | Where-Object type -CEQ 'Microsoft.KeyVault/vaults'
$endpoint = $foundation.resources | Where-Object type -CEQ 'Microsoft.Network/privateEndpoints'
$dns = $foundation.resources | Where-Object type -CEQ 'Microsoft.Network/privateEndpoints/privateDnsZoneGroups'
$vnet = $foundation.resources | Where-Object type -CEQ 'Microsoft.Network/virtualNetworks'
if ($vault.properties.publicNetworkAccess -cne 'Disabled' -or $vault.properties.networkAcls.bypass -cne 'None' -or
    $vault.properties.networkAcls.defaultAction -cne 'Deny' -or $vault.properties.enableRbacAuthorization -ne $true -or
    ($vnet.properties.subnets | Where-Object name -CEQ 'private-endpoints').properties.delegations -or
    -not ($vnet.properties.subnets | Where-Object name -CEQ 'private-endpoints') -or
    $endpoint.properties.subnet.id -notmatch '/subnets/private-endpoints' -or
    $endpoint.properties.privateLinkServiceConnections[0].properties.groupIds[0] -cne 'vault' -or
    $endpoint.properties.privateLinkServiceConnections[0].properties.privateLinkServiceId -notmatch 'Microsoft\.KeyVault/vaults' -or
    $dns.properties.privateDnsZoneConfigs[0].properties.privateDnsZoneId -notmatch 'privatelink\.vaultcore\.azure\.net' -or
    -not ($foundation.resources | Where-Object { $_.type -ceq 'Microsoft.Network/privateDnsZones/virtualNetworkLinks' -and $_.name -match 'privatelink\.vaultcore\.azure\.net' })) {
    throw 'The vault must use private access, deny public requests and resolve through VNet DNS.'
}

$database = $foundation.resources | Where-Object type -CEQ 'Microsoft.DBforPostgreSQL/flexibleServers'
$tls = $foundation.resources | Where-Object type -CEQ 'Microsoft.DBforPostgreSQL/flexibleServers/configurations'
$environment = $foundation.resources | Where-Object type -CEQ 'Microsoft.App/managedEnvironments'
$registry = $foundation.resources | Where-Object type -CEQ 'Microsoft.ContainerRegistry/registries'
$workspace = $foundation.resources | Where-Object type -CEQ 'Microsoft.OperationalInsights/workspaces'
$vaultAudit = $foundation.resources | Where-Object name -CEQ 'retailflow-vault-audit'
if ($database.properties.network.publicNetworkAccess -cne 'Disabled' -or !$database.properties.network.privateDnsZoneArmResourceId -or
    $database.properties.network.delegatedSubnetResourceId -notmatch '/subnets/postgres' -or
    $tls.name -notmatch 'require_secure_transport' -or $tls.properties.value -cne 'on' -or
    $environment.properties.vnetConfiguration.internal -cne "[variables('staging')]" -or
    $environment.properties.publicNetworkAccess -cne "[if(variables('staging'), 'Disabled', 'Enabled')]" -or
    $registry.properties.adminUserEnabled -ne $false -or $registry.properties.anonymousPullEnabled -ne $false -or
    $workspace.properties.features.disableLocalAuth -ne $true -or $vaultAudit.scope -notmatch 'Microsoft\.KeyVault/vaults' -or
    $vaultAudit.properties.logs[0].category -cne 'AuditEvent' -or $vaultAudit.properties.logs[0].enabled -ne $true) {
    throw 'Database TLS, private staging or Azure Monitor audit settings drifted.'
}

$workloads = Build-Template workloads
$smoke = (Build-Template staging-smoke).resources | Where-Object type -CEQ 'Microsoft.App/jobs'
foreach ($workload in $workloads.resources.api, $workloads.resources.worker, $workloads.resources.initialization, $smoke) {
    $config = $workload.properties.configuration
    $identity = $config.identitySettings[0].identity
    if ($config.identitySettings.Count -ne 1 -or $config.identitySettings[0].lifecycle -cne 'None' -or
        $workload.identity.type -cne 'UserAssigned' -or $config.registries.Count -ne 1 -or $config.registries[0].identity -cne $identity -or
        !$config.secrets.Count) {
        throw 'Each workload must use its managed identity only for platform access to ACR and Key Vault references.'
    }
    if (@($config.secrets | Where-Object { !$_.keyVaultUrl -or $_.identity -cne $identity -or $_.value }).Count) {
        throw 'A workload credential is not bound through its Key Vault reference.'
    }
}
$api = $workloads.resources.api.properties
$container = $api.template.containers[0]
$ingress = $api.configuration.ingress
if ($api.configuration.secrets.Count -ne 3 -or
    !($api.configuration.secrets.keyVaultUrl -match "api-tls-cert/.+parameters\('tlsCertVersion'\)") -or
    !($api.configuration.secrets.keyVaultUrl -match "api-tls-key/.+parameters\('tlsKeyVersion'\)") -or
    $container.env -notmatch "ASPNETCORE_HTTP_PORTS'.*?if\(variables\('staging'\), '', '8080'\)" -or
    $container.env -notmatch "ASPNETCORE_HTTPS_PORTS'.*?if\(variables\('staging'\), '8080;8081', '8081'\)") {
    throw 'Versioned TLS material and separate HTTPS probe listeners are required.'
}
foreach ($type in 'Startup', 'Liveness', 'Readiness') {
    $probe = @($container.probes | Where-Object type -CEQ $type)
    $path = if ($type -eq 'Readiness') { '/health/ready' } else { '/health/live' }
    if ($probe.Count -ne 1 -or $probe[0].httpGet.scheme -cne 'HTTPS' -or
        $probe[0].httpGet.port -ne 8081 -or $probe[0].httpGet.path -cne $path) {
        throw "Invalid hosted $type probe."
    }
}
$guard = $workloads.resources.linkGuard
$policy = $guard.properties.template | ConvertTo-Json -Depth 100 -Compress
if (!$ingress.Contains("'external', variables('externalDemo'), 'allowInsecure', false(), 'targetPort', 8080, 'transport', 'http'") -or
    $ingress -match 'additionalPortMappings|8081' -or $workloads.parameters.phase.defaultValue -cne 'bootstrap' -or
    $workloads.variables.externalDemo -notmatch 'link-demo.+linked-demo.+demo.+fail\(' -or
    $workloads.variables.linked -notmatch "variables\('demo'\).+'linked-demo'" -or
    $guard.condition -cne "[variables('linked')]" -or
    $container.env -notmatch "if\(variables\('linked'\).+Deployment__IngressProxyCidrs.+reference\('linkGuard'\).outputs.validatedPeers" -or
    $policy -notmatch 'backendResourceId' -or $policy -notmatch 'provisioningState' -or
    $policy -notmatch 'unauthenticatedClientAction' -or $policy -notmatch 'azureStaticWebApps' -or
    $policy -notmatch 'excludedPaths' -or $guard.properties.template.outputs.validatedPeers.value -notmatch 'fail\(') {
    throw 'Demo ingress must remain closed until platform authentication and the site link are verified.'
}
if ($workloads.resources.worker.properties.configuration.ingress -or $smoke.properties.configuration.ingress -or
    $workloads.resources.initialization.properties.configuration.ingress) {
    throw 'Only the API may expose workload ingress.'
}
$null = Build-Template access
$federation = Build-Template github-identity
$credential = @($federation.resources | Where-Object type -like '*/federatedIdentityCredentials')
$v = $federation.variables
if ($credential.Count -ne 1 -or $credential[0].condition -cne "[variables('federationEnabled')]" -or
    $credential[0].properties.issuer -cne 'https://token.actions.githubusercontent.com' -or
    ($credential[0].properties.audiences -join ',') -cne 'api://AzureADTokenExchange' -or
    $credential[0].properties.subject -cne "[variables('subject')]" -or
    $v.repository -cne '19nAm11@152762472/RetailFlow@1488021785' -or
    $v.subject -cne "[format('repo:{0}:environment:{1}', variables('repository'), parameters('githubEnvironment'))]" -or
    ($federation.parameters.githubEnvironment.allowedValues -join ',') -cne 'registry-publication,staging,demo' -or
    ($v.stagingJobs -join ',') -cne 'rf-demo-migration,rf-demo-staging-smoke' -or
    ($v.appNames -join ',') -cne 'rf-demo-api,rf-demo-worker') {
    throw 'GitHub environment, immutable repository identity or target drifted.'
}
$assignments = @($federation.resources | Where-Object type -like '*/roleAssignments')
$registryGrant = @($assignments | Where-Object { $_.scope -match '/registries' })
if ($registryGrant.Count -ne 1 -or $registryGrant[0].scope -notmatch "Microsoft.ContainerRegistry/registries'.+variables\('registryName'\)" -or
    $v.publishesImages -cne "[equals(parameters('githubEnvironment'), 'registry-publication')]" -or
    $v.deploysApps -cne "[and(not(variables('publishesImages')), equals(resourceGroup().name, format('rg-retailflow-{0}', parameters('githubEnvironment'))))]" -or
    $v.deploysStaging -cne "[and(variables('deploysApps'), equals(parameters('githubEnvironment'), 'staging'))]" -or
    ($v.publisherRoleIds -join ',') -cne '8311e382-0749-4cb8-b61a-304f252e45ec,577a9874-89fd-4f24-9dbd-b5034d0ad23a' -or
    $registryGrant[0].properties.roleDefinitionId -notmatch "subscriptionResourceId\('Microsoft.Authorization/roleDefinitions'.+publisherRoleIds") {
    throw 'Publisher can receive only the reviewed registry-scoped upload and import roles.'
}
$scopes = @{ registries='publishesImages'; containerApps='deploysApps'; jobs='deploysStaging'; managedEnvironments='deploysStaging' }
if ($assignments.Count -ne $scopes.Count) { throw 'Unexpected release grants.' }
foreach ($scope in $scopes.Keys) {
    $grant = @($assignments | Where-Object { $_.scope -match "/$scope'" })
    if ($grant.Count -ne 1 -or $grant[0].condition -cne "[variables('$($scopes[$scope])')]") {
        throw "Unexpected release scope for $scope."
    }
}
$roles = @($federation.resources | Where-Object type -like '*/roleDefinitions')
$actions = @($roles.properties.permissions.actions)
$expectedActions = 'Microsoft.App/containerApps/read','Microsoft.App/containerApps/write','Microsoft.App/containerApps/revisions/read',
    'Microsoft.App/jobs/read','Microsoft.App/jobs/start/action','Microsoft.App/jobs/executions/read','Microsoft.App/jobs/execution/read',
    'Microsoft.App/managedEnvironments/read'
if ((Compare-Object $expectedActions $actions) -or @($roles.properties.permissions.dataActions | Where-Object { $_ }).Count) {
    throw 'Unexpected role actions on a release identity.'
}

foreach ($template in $foundation, $workloads) {
    if ($template.variables.staging -notmatch "resourceGroup\(\).name.+rg-retailflow-.+targetProfile.+fail\(") {
        throw 'A parameter file must be bound to its own resource group.'
    }
}
# Build synthetic parameter sets even on untrusted PRs. Never use ambient deployment settings.
foreach ($profile in 'staging','demo') {
    $prefix = if ($profile -eq 'demo') { 'RETAILFLOW_' } else { 'RETAILFLOW_STAGING_' }
    $values = @{
        BOOTSTRAP_VAULT_SUBSCRIPTION='11111111-2222-3333-4444-555555555555'
        BOOTSTRAP_VAULT_GROUP="fixture-$profile"; BOOTSTRAP_VAULT_NAME="fixture-$profile"
        API_DIGEST=('a'*64); WORKER_DIGEST=('b'*64); MIGRATION_DIGEST=('c'*64)
        AUTH_ISSUER="https://$profile.example.invalid/"; AUTH_AUDIENCE="fixture-$profile"
        PROBE_CIDRS='10.85.0.2/32'; DEPLOYMENT_PHASE='verified-internal'; ADMIN_MFA_CLAIM=''
    }
    $tls = if ($profile -eq 'demo') { 'DEMO_' } else { '' }
    $values["${tls}TLS_CERT_VERSION"] = 'd'*32
    $values["${tls}TLS_KEY_VERSION"] = 'e'*32
    if ($profile -eq 'demo') {
        $values.DEPLOYMENT_PHASE = 'linked-demo'
        $values.DEMO_LINK_NAME = 'fixture'
        $values.DEMO_INGRESS_PROXY_CIDRS = '10.84.0.2/32'
    }
    $saved = @{}
    try {
        foreach ($key in $values.Keys) {
            $saved[$key] = [Environment]::GetEnvironmentVariable($prefix+$key)
            [Environment]::SetEnvironmentVariable($prefix+$key, $values[$key])
        }
        foreach ($name in 'foundation','workloads') {
            $file = Join-Path $templates "$name.$profile.bicepparam"
            $compiled = & $Bicep build-params $file --stdout | Out-String | ConvertFrom-Json -Depth 100
            $params = ($compiled.parametersJson | ConvertFrom-Json).parameters
            if ($params.targetProfile.value -cne $profile) { throw "Wrong profile for $file." }
            if ($name -eq 'foundation') {
                if (!$params.postgresAdministratorPassword.reference.keyVault.id -or $params.postgresAdministratorPassword.value) {
                    throw 'Bootstrap password must be a Key Vault reference.'
                }
            } elseif ($params.authIssuer.value -cne $values.AUTH_ISSUER -or $params.authAudience.value -cne $values.AUTH_AUDIENCE -or
                $params.phase.value -cne $values.DEPLOYMENT_PHASE -or $params.tlsCertVersion.value -cne ('d'*32) -or
                $params.tlsKeyVersion.value -cne ('e'*32) -or $params.demoIngressProxyCidrs.value -cne $values.DEMO_INGRESS_PROXY_CIDRS) {
                throw "Unexpected workload parameter bindings for $profile."
            }
        }
    } finally {
        foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($prefix+$key, $saved[$key]) }
    }
}
'Four synthetic parameter sets and immutable GitHub subject, role and grant checks passed.'
'Compiled Azure templates verified private data access, workload identity isolation, and restricted audit logging.'

$costTemplate = Build-Template budget
$budget = @($costTemplate.resources | Where-Object type -CEQ 'Microsoft.Consumption/budgets')
if ($budget.Count -ne 1 -or $budget.condition -cne "[variables('retailFlowGroup')]" -or
    $budget.properties.timeGrain -cne 'Monthly' -or $budget.properties.category -cne 'Cost' -or
    $budget.properties.amount -cne "[parameters('monthlyAmount')]" -or
    $costTemplate.parameters.notificationEmail.type -ne 'securestring' -or $budget.properties.notifications.Count -ne 4 -or
    $costTemplate.variables.retailFlowGroup -cne "[contains(createArray('rg-retailflow-demo', 'rg-retailflow-staging'), resourceGroup().name)]") {
    throw 'The budget must require explicit owner inputs and be scoped to a RetailFlow environment.'
}
$thresholds = @{ actual50 = 50; actual80 = 80; actual100 = 100; forecast100 = 100 }
foreach ($alert in $budget.properties.notifications.GetEnumerator()) {
    $notification = $alert.Value
    $type = if ($alert.Key -ceq 'forecast100') { 'Forecasted' } else { 'Actual' }
    if ($notification.enabled -ne $true -or $notification.operator -cne 'GreaterThanOrEqualTo' -or
        $notification.threshold -ne $thresholds[$alert.Key] -or $notification.thresholdType -cne $type -or
        $notification.contactEmails.Count -ne 1 -or $notification.contactEmails[0] -cne "[parameters('notificationEmail')]" -or
        $notification.contactGroups -or $notification.contactRoles) {
        throw 'Budget alerts must email the approved contact at the reviewed thresholds without automated actions.'
    }
}
'Compiled the resource-group budget and verified the actual and forecast alert thresholds.'

& "$PSScriptRoot/database-init-infra.tests.ps1" -Bicep $Bicep
