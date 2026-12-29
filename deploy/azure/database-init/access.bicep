targetScope = 'resourceGroup'

param bootstrapVaultGroup string
param vaultDnsGroup string

var stagingLocation = resourceGroup().name == 'rg-retailflow-staging' ? 'westus3' : fail('Database initialization requires the RetailFlow staging group.')
var tags = { application: 'RetailFlow', environment: 'staging', purpose: 'database-initialization' }

resource vnet 'Microsoft.Network/virtualNetworks@2024-05-01' existing = {
  name: 'rf-demo-vnet'
}
resource subnet 'Microsoft.Network/virtualNetworks/subnets@2024-05-01' existing = {
  parent: vnet
  name: 'private-endpoints'
}
resource registry 'Microsoft.ContainerRegistry/registries@2025-11-01' existing = {
  name: 'rfdemockmuhabte5aqa'
}
resource vault 'Microsoft.KeyVault/vaults@2024-11-01' existing = {
  name: 'rfstgbootb89b449d'
  scope: resourceGroup(bootstrapVaultGroup)
}
resource zone 'Microsoft.Network/privateDnsZones@2024-06-01' existing = {
  name: 'privatelink.vaultcore.azure.net'
  scope: resourceGroup(vaultDnsGroup)
}

resource endpoint 'Microsoft.Network/privateEndpoints@2024-05-01' = {
  name: 'rf-staging-bootstrap-vault-pe'
  location: stagingLocation
  tags: tags
  properties: {
    subnet: { id: subnet.id }
    privateLinkServiceConnections: [{
      name: 'bootstrap-vault'
      properties: { privateLinkServiceId: vault.id, groupIds: ['vault'] }
    }]
  }
}
resource zoneGroup 'Microsoft.Network/privateEndpoints/privateDnsZoneGroups@2024-05-01' = {
  parent: endpoint
  name: 'vault'
  properties: {
    privateDnsZoneConfigs: [{ name: 'vault', properties: { privateDnsZoneId: zone.id } }]
  }
}

resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'rf-demo-db-init'
  location: stagingLocation
  tags: tags
}
var acrPull = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '7f951dda-4ed3-4680-a7ca-43fe172d538d')
resource pull 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(registry.id, identity.id, acrPull)
  scope: registry
  properties: {
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: acrPull
  }
}

module bootstrapRead 'secret-access.bicep' = {
  name: 'rf-staging-db-init-secret-access-${uniqueString(deployment().name, resourceGroup().id)}'
  scope: resourceGroup(bootstrapVaultGroup)
  params: { bootstrapVaultName: vault.name, principalId: identity.properties.principalId }
}
