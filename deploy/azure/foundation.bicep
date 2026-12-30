targetScope = 'resourceGroup'

@allowed(['staging', 'demo'])
param targetProfile string

@description('Region approved for both Container Apps and PostgreSQL Flexible Server.')
param location string = resourceGroup().location

@description('A region that supports Azure Static Web Apps.')
param staticSiteLocation string = 'eastus2'

param vnetCidr string = '10.84.0.0/23'
param appSubnetCidr string = '10.84.0.0/26'
param databaseSubnetCidr string = '10.84.0.64/28'
param privateEndpointsSubnetCidr string = '10.84.0.80/28'

@description('Use a compatible, generally available major supported by the chosen region.')
param postgresVersion string = '18'

param postgresSku string = 'Standard_B1ms'

@minValue(32)
param postgresStorageGiB int = 32

@description('Bootstrap login. Keep it out of all runtime PostgreSQL connection strings.')
param postgresAdministrator string = 'rf_pg_operator'

@secure()
@description('Resolve from an approved bootstrap vault in the deployment parameters.')
param postgresAdministratorPassword string

var suffix = uniqueString(resourceGroup().id)
var prefix = 'rf-demo'
var staging = resourceGroup().name == 'rg-retailflow-${targetProfile}' ? targetProfile == 'staging' : fail('Foundation profile and target group differ.')
var tags = { application: 'RetailFlow', environment: staging ? 'staging' : 'demo', managedBy: 'bicep' }
var workloadNames = ['api', 'worker', 'migration', 'topology']
var acrPullRole = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '7f951dda-4ed3-4680-a7ca-43fe172d538d')

resource vnet 'Microsoft.Network/virtualNetworks@2024-05-01' = {
  name: '${prefix}-vnet'
  location: location
  tags: tags
  properties: {
    addressSpace: { addressPrefixes: [vnetCidr] }
    privateEndpointVNetPolicies: 'Disabled'
    subnets: [
      {
        name: 'apps'
        properties: {
          addressPrefix: appSubnetCidr
          delegations: [{ name: 'container-apps', properties: { serviceName: 'Microsoft.App/environments' } }]
        }
      }
      {
        name: 'postgres'
          properties: {
            addressPrefix: databaseSubnetCidr

            serviceEndpoints: [
              {
                service: 'Microsoft.Storage'
              }
            ]

            delegations: [
              {
                name: 'postgres-flexible-server'
                properties: {
                  serviceName: 'Microsoft.DBforPostgreSQL/flexibleServers'
                }
              }
            ]
          }
      }
      {
        name: 'private-endpoints'
        properties: {
          addressPrefix: privateEndpointsSubnetCidr
          privateEndpointNetworkPolicies: 'Disabled'
        }
      }
    ]
  }
}

resource pgDns 'Microsoft.Network/privateDnsZones@2024-06-01' = {
  name: '${prefix}-${suffix}.private.postgres.database.azure.com'
  location: 'global'
  tags: tags
}

resource pgDnsLink 'Microsoft.Network/privateDnsZones/virtualNetworkLinks@2024-06-01' = {
  parent: pgDns
  name: '${prefix}-link'
  location: 'global'
  properties: {
    virtualNetwork: { id: vnet.id }
    registrationEnabled: false
  }
}

resource postgres 'Microsoft.DBforPostgreSQL/flexibleServers@2025-08-01' = {
  name: '${prefix}-pg-${suffix}'
  location: location
  tags: tags
  sku: { name: postgresSku, tier: 'Burstable' }
  properties: {
    version: postgresVersion
    administratorLogin: postgresAdministrator
    administratorLoginPassword: postgresAdministratorPassword
    authConfig: { activeDirectoryAuth: 'Disabled', passwordAuth: 'Enabled' }
    storage: { storageSizeGB: postgresStorageGiB, autoGrow: 'Disabled' }
    backup: { backupRetentionDays: 14, geoRedundantBackup: 'Disabled' }
    highAvailability: { mode: 'Disabled' }
    network: {
      publicNetworkAccess: 'Disabled'
      delegatedSubnetResourceId: '${vnet.id}/subnets/postgres'
      privateDnsZoneArmResourceId: pgDns.id
    }
  }
  dependsOn: [pgDnsLink]
}

resource postgresTls 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2025-08-01' = {
  parent: postgres
  name: 'require_secure_transport'
  properties: { source: 'user-override', value: 'on' }
}

resource database 'Microsoft.DBforPostgreSQL/flexibleServers/databases@2025-08-01' = {
  parent: postgres
  name: 'retailflow'
  properties: { charset: 'UTF8', collation: 'en_US.utf8' }
}

resource registry 'Microsoft.ContainerRegistry/registries@2025-11-01' = {
  name: 'rfdemo${suffix}'
  location: location
  tags: tags
  sku: { name: 'Basic' }
  properties: {
    adminUserEnabled: false
    anonymousPullEnabled: false
    roleAssignmentMode: 'LegacyRegistryPermissions'
  }
}

resource vault 'Microsoft.KeyVault/vaults@2024-11-01' = {
  name: '${prefix}-${suffix}'
  location: location
  tags: tags
  properties: {
    tenantId: tenant().tenantId
    sku: { family: 'A', name: 'standard' }
    enableRbacAuthorization: true
    publicNetworkAccess: 'Disabled'
    networkAcls: { bypass: 'None', defaultAction: 'Deny' }
    enableSoftDelete: true
    softDeleteRetentionInDays: 14
    enablePurgeProtection: true
    accessPolicies: []
  }
}

resource vaultDns 'Microsoft.Network/privateDnsZones@2024-06-01' = {
  name: 'privatelink.vaultcore.azure.net'
  location: 'global'
  tags: tags
}

resource vaultDnsLink 'Microsoft.Network/privateDnsZones/virtualNetworkLinks@2024-06-01' = {
  parent: vaultDns
  name: '${prefix}-vault-link'
  location: 'global'
  properties: {
    virtualNetwork: { id: vnet.id }
    registrationEnabled: false
  }
}

resource vaultEndpoint 'Microsoft.Network/privateEndpoints@2024-05-01' = {
  name: '${prefix}-vault-pe'
  location: location
  tags: tags
  properties: {
    subnet: { id: '${vnet.id}/subnets/private-endpoints' }
    privateLinkServiceConnections: [{
      name: 'runtime-vault'
      properties: {
        privateLinkServiceId: vault.id
        groupIds: ['vault']
      }
    }]
  }
}

resource vaultEndpointDns 'Microsoft.Network/privateEndpoints/privateDnsZoneGroups@2024-05-01' = {
  parent: vaultEndpoint
  name: 'vault'
  properties: {
    privateDnsZoneConfigs: [{ name: 'vault', properties: { privateDnsZoneId: vaultDns.id } }]
  }
  dependsOn: [vaultDnsLink]
}

resource identities 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = [for workload in workloadNames: {
  name: '${prefix}-${workload}'
  location: location
  tags: tags
}]

resource registryPull 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for (workload, index) in workloadNames: {
  name: guid(registry.id, identities[index].id, acrPullRole)
  scope: registry
  properties: {
    roleDefinitionId: acrPullRole
    principalId: identities[index].properties.principalId
    principalType: 'ServicePrincipal'
  }
}]

resource appEnvironment 'Microsoft.App/managedEnvironments@2025-07-01' = {
  name: '${prefix}-aca'
  location: location
  tags: tags
  properties: {
    publicNetworkAccess: staging ? 'Disabled' : 'Enabled'
    vnetConfiguration: {
      infrastructureSubnetId: '${vnet.id}/subnets/apps'
      internal: staging
    }
    workloadProfiles: [{ name: 'Consumption', workloadProfileType: 'Consumption' }]
    appLogsConfiguration: { destination: 'azure-monitor' }
  }
}

resource logWorkspace 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: '${prefix}-logs-${suffix}'
  location: location
  tags: tags
  properties: {
    sku: { name: 'PerGB2018' }
    features: { disableLocalAuth: true }
    retentionInDays: 30
    workspaceCapping: { dailyQuotaGb: json('0.2') }
  }
}

resource appDiagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = {
  name: 'retailflow-container-logs'
  scope: appEnvironment
  properties: {
    workspaceId: logWorkspace.id
    logs: [
      { category: 'ContainerAppConsoleLogs', enabled: true }
      { category: 'ContainerAppSystemLogs', enabled: true }
    ]
  }
}

resource vaultDiagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = {
  name: 'retailflow-vault-audit'
  scope: vault
  properties: {
    workspaceId: logWorkspace.id
    logAnalyticsDestinationType: 'Dedicated'
    logs: [{ category: 'AuditEvent', enabled: true }]
  }
}

resource staticSite 'Microsoft.Web/staticSites@2024-11-01' = if (!staging) {
  name: '${prefix}-web-${suffix}'
  location: staticSiteLocation
  tags: tags
  sku: { name: 'Standard', tier: 'Standard' }
  properties: {
    provider: 'Custom'
    stagingEnvironmentPolicy: 'Disabled'
    allowConfigFileUpdates: true
  }
}

output registryName string = registry.name
output registryServer string = registry.properties.loginServer
output postgresHost string = postgres.properties.fullyQualifiedDomainName
output databaseName string = database.name
output vaultName string = vault.name
output staticSiteName string = staging ? '' : staticSite.name
output staticSiteHost string = staging ? '' : staticSite!.properties.defaultHostname
