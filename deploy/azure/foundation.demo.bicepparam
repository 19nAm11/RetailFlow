using './foundation.bicep'

param targetProfile = 'demo'

param location = 'eastus2'
param staticSiteLocation = 'eastus2'
param postgresAdministratorPassword = getSecret(
  readEnvironmentVariable('RETAILFLOW_BOOTSTRAP_VAULT_SUBSCRIPTION'),
  readEnvironmentVariable('RETAILFLOW_BOOTSTRAP_VAULT_GROUP'),
  readEnvironmentVariable('RETAILFLOW_BOOTSTRAP_VAULT_NAME'),
  'retailflow-postgres-bootstrap'
)
