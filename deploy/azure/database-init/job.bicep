targetScope = 'resourceGroup'

param bootstrapVaultGroup string

@minLength(64)
@maxLength(64)
param imageDigest string

@minLength(32)
@maxLength(32)
param bootstrapSecretVersion string

func isLowerHex(value string) bool => empty(filter(range(0, length(value)), i => !contains('0123456789abcdef', substring(value, i, 1))))

resource environment 'Microsoft.App/managedEnvironments@2025-07-01' existing = {
  name: 'rf-demo-aca'
}
resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' existing = {
  name: 'rf-demo-db-init'
}
resource vault 'Microsoft.KeyVault/vaults@2024-11-01' existing = {
  name: 'rfstgbootb89b449d'
  scope: resourceGroup(bootstrapVaultGroup)
}
var location = resourceGroup().name == 'rg-retailflow-staging' ? 'westus3' : fail('Database initialization requires the RetailFlow staging group.')
var privateStaging = environment.location == 'westus3' && environment.properties.publicNetworkAccess == 'Disabled' && (environment.properties.vnetConfiguration.?internal ?? false)
var image = isLowerHex(imageDigest) ? 'rfdemockmuhabte5aqa.azurecr.io/retailflow-db-init@sha256:${imageDigest}' : fail('Supply a lowercase SHA-256 digest.')
var version = isLowerHex(bootstrapSecretVersion) ? bootstrapSecretVersion : fail('Supply a lowercase Key Vault version ID.')

resource initialization 'Microsoft.App/jobs@2025-07-01' = {
  name: 'rf-staging-db-init'
  location: location
  tags: { application: 'RetailFlow', environment: 'staging', purpose: 'database-initialization' }
  identity: { type: 'UserAssigned', userAssignedIdentities: { '${identity.id}': {} } }
  properties: {
    environmentId: privateStaging ? environment.id : fail('Database initialization requires the West US 3 private staging environment.')
    workloadProfileName: 'Consumption'
    configuration: {
      triggerType: 'Manual'
      replicaTimeout: 120
      replicaRetryLimit: 0
      manualTriggerConfig: { parallelism: 1, replicaCompletionCount: 1 }
      identitySettings: [{ identity: identity.id, lifecycle: 'None' }]
      registries: [{ server: 'rfdemockmuhabte5aqa.azurecr.io', identity: identity.id }]
      secrets: [{
        name: 'database-bootstrap'
        keyVaultUrl: uri(vault.properties.vaultUri, 'secrets/retailflow-staging-postgres-bootstrap/${version}')
        identity: identity.id
      }]
    }
    template: {
      containers: [{
        name: 'initialize-roles'
        image: image
        resources: { cpu: json('0.25'), memory: '0.5Gi' }
        env: [
          { name: 'PGHOST', value: 'rf-demo-pg-ckmuhabte5aqa.postgres.database.azure.com' }
          { name: 'PGPORT', value: '5432' }
          { name: 'PGDATABASE', value: 'retailflow' }
          { name: 'PGUSER', value: 'rf_pg_operator' }
          { name: 'PGSSLMODE', value: 'verify-full' }
          { name: 'PGSSLROOTCERT', value: 'system' }
          { name: 'PGPASSWORD', secretRef: 'database-bootstrap' }
        ]
      }]
    }
  }
}
