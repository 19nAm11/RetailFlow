using './foundation.bicep'

param targetProfile = 'staging'

param location = 'westus3'
param postgresSku = 'Standard_B2als_v2'

param vnetCidr = '10.85.0.0/23'
param appSubnetCidr = '10.85.0.0/26'
param databaseSubnetCidr = '10.85.0.64/28'
param privateEndpointsSubnetCidr = '10.85.0.80/28'
param postgresAdministratorPassword = getSecret(
  readEnvironmentVariable('RETAILFLOW_STAGING_BOOTSTRAP_VAULT_SUBSCRIPTION'),
  readEnvironmentVariable('RETAILFLOW_STAGING_BOOTSTRAP_VAULT_GROUP'),
  readEnvironmentVariable('RETAILFLOW_STAGING_BOOTSTRAP_VAULT_NAME'),
  'retailflow-staging-postgres-bootstrap'
)
