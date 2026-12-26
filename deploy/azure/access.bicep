targetScope = 'resourceGroup'

var prefix = 'rf-demo'
var suffix = uniqueString(resourceGroup().id)
var profile = resourceGroup().name == 'rg-retailflow-staging' ? 'staging' : (resourceGroup().name == 'rg-retailflow-demo' ? 'demo' : fail('Unexpected RetailFlow resource group.'))
var bindings = [
  { workload: 'api', secret: 'retailflow-api-db' }
  { workload: 'worker', secret: 'retailflow-worker-db' }
  { workload: 'worker', secret: 'retailflow-worker-amqp' }
  { workload: 'migration', secret: 'retailflow-migration-password' }
  { workload: 'topology', secret: 'retailflow-topology-amqp' }
  { workload: 'api', secret: 'retailflow-${profile}-api-tls-cert' }
  { workload: 'api', secret: 'retailflow-${profile}-api-tls-key' }
]
var secretsUserRole = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '4633458b-17de-408a-b874-0445c86b69e6')

resource vault 'Microsoft.KeyVault/vaults@2024-11-01' existing = {
  name: '${prefix}-${suffix}'
}

resource secrets 'Microsoft.KeyVault/vaults/secrets@2024-11-01' existing = [for binding in bindings: {
  parent: vault
  name: binding.secret
}]

resource identities 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' existing = [for binding in bindings: {
  name: '${prefix}-${binding.workload}'
}]

resource secretRead 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for (binding, index) in bindings: {
  name: guid(secrets[index].id, identities[index].id, secretsUserRole)
  scope: secrets[index]
  properties: {
    roleDefinitionId: secretsUserRole
    principalId: identities[index].properties.principalId
    principalType: 'ServicePrincipal'
  }
}]
