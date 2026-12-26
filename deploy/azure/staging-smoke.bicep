targetScope = 'resourceGroup'

param location string = 'eastus2'
@minLength(64)
@maxLength(64)
param smokeDigest string
param apiHostname string
@description('Optional public PEM CA certificate for the private staging API listener.')
param apiCaPem string = ''
param authIssuer string
param authAudience string
param smokeClientId string
param storeId string
param otherStoreId string
param productId string

var staging = resourceGroup().name == 'rg-retailflow-staging'
var suffix = uniqueString(resourceGroup().id)
var tags = { application: 'RetailFlow', environment: 'staging', managedBy: 'bicep' }

resource environment 'Microsoft.App/managedEnvironments@2025-07-01' existing = { name: 'rf-demo-aca' }
resource registry 'Microsoft.ContainerRegistry/registries@2025-11-01' existing = { name: 'rfdemo${suffix}' }
resource postgres 'Microsoft.DBforPostgreSQL/flexibleServers@2025-08-01' existing = { name: 'rf-demo-pg-${suffix}' }
resource vault 'Microsoft.KeyVault/vaults@2024-11-01' existing = { name: 'rf-demo-${suffix}' }

resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = if (staging) {
  name: 'rf-demo-staging-smoke'
  location: location
  tags: tags
}

var acrPull = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '7f951dda-4ed3-4680-a7ca-43fe172d538d')
resource registryAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (staging) {
  name: guid(registry.id, identity.id, acrPull)
  scope: registry
  properties: {
    principalId: identity!.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: acrPull
  }
}

resource observerSecret 'Microsoft.KeyVault/vaults/secrets@2024-11-01' existing = {
  parent: vault
  name: 'retailflow-staging-smoke-db-password'
}
resource clientSecret 'Microsoft.KeyVault/vaults/secrets@2024-11-01' existing = {
  parent: vault
  name: 'retailflow-staging-smoke-client-secret'
}

var secretsUser = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '4633458b-17de-408a-b874-0445c86b69e6')
resource observerAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (staging) {
  name: guid(observerSecret.id, identity.id, secretsUser)
  scope: observerSecret
  properties: {
    principalId: identity!.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: secretsUser
  }
}
resource clientAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (staging) {
  name: guid(clientSecret.id, identity.id, secretsUser)
  scope: clientSecret
  properties: {
    principalId: identity!.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: secretsUser
  }
}

resource smoke 'Microsoft.App/jobs@2025-07-01' = if (staging) {
  name: 'rf-demo-staging-smoke'
  location: location
  tags: tags
  identity: { type: 'UserAssigned', userAssignedIdentities: { '${identity.id}': {} } }
  properties: {
    environmentId: environment.id
    workloadProfileName: 'Consumption'
    configuration: {
      triggerType: 'Manual'
      replicaTimeout: 360
      replicaRetryLimit: 0
      manualTriggerConfig: { parallelism: 1, replicaCompletionCount: 1 }
      identitySettings: [{ identity: identity.id, lifecycle: 'None' }]
      registries: [{ server: registry.properties.loginServer, identity: identity.id }]
      secrets: [
        { name: 'observer-db', keyVaultUrl: uri(vault.properties.vaultUri, 'secrets/${observerSecret.name}'), identity: identity.id }
        { name: 'oidc-client', keyVaultUrl: uri(vault.properties.vaultUri, 'secrets/${clientSecret.name}'), identity: identity.id }
      ]
    }
    template: {
      containers: [
        {
          name: 'smoke'
          image: '${registry.properties.loginServer}/retailflow-staging-smoke@sha256:${smokeDigest}'
          resources: { cpu: json('0.25'), memory: '0.5Gi' }
          env: [
            { name: 'PGHOST', value: postgres.properties.fullyQualifiedDomainName }
            { name: 'PGPORT', value: '5432' }
            { name: 'PGDATABASE', value: 'retailflow' }
            { name: 'PGUSER', value: 'retailflow_smoke' }
            { name: 'PGSSLMODE', value: 'verify-full' }
            { name: 'PGSSLROOTCERT', value: 'system' }
            { name: 'PGCONNECT_TIMEOUT', value: '5' }
            { name: 'PGPASSWORD', secretRef: 'observer-db' }
            { name: 'SMOKE_ENVIRONMENT', value: 'staging' }
            { name: 'SMOKE_API_HOST', value: apiHostname }
            { name: 'SMOKE_API_IP', value: environment.properties.staticIp }
            { name: 'SMOKE_API_CA_PEM', value: apiCaPem }
            { name: 'SMOKE_AUTH_ISSUER', value: authIssuer }
            { name: 'SMOKE_AUTH_AUDIENCE', value: authAudience }
            { name: 'SMOKE_CLIENT_ID', value: smokeClientId }
            { name: 'SMOKE_CLIENT_SECRET', secretRef: 'oidc-client' }
            { name: 'SMOKE_STORE_ID', value: toLower(storeId) }
            { name: 'SMOKE_OTHER_STORE_ID', value: toLower(otherStoreId) }
            { name: 'SMOKE_PRODUCT_ID', value: toLower(productId) }
          ]
        }
      ]
    }
  }
  dependsOn: [registryAccess, observerAccess, clientAccess]
}
