using './workloads.bicep'

param targetProfile = 'staging'

param location = 'eastus2'
param phase = readEnvironmentVariable('RETAILFLOW_STAGING_DEPLOYMENT_PHASE', 'bootstrap')
param apiDigest = readEnvironmentVariable('RETAILFLOW_STAGING_API_DIGEST')
param workerDigest = readEnvironmentVariable('RETAILFLOW_STAGING_WORKER_DIGEST')
param migrationDigest = readEnvironmentVariable('RETAILFLOW_STAGING_MIGRATION_DIGEST')
param authIssuer = readEnvironmentVariable('RETAILFLOW_STAGING_AUTH_ISSUER')
param authAudience = readEnvironmentVariable('RETAILFLOW_STAGING_AUTH_AUDIENCE')
param readinessAllowedNetworks = split(readEnvironmentVariable('RETAILFLOW_STAGING_PROBE_CIDRS'), ',')
param adminMfaTimestampClaim = readEnvironmentVariable('RETAILFLOW_STAGING_ADMIN_MFA_CLAIM', '')
param tlsCertVersion = readEnvironmentVariable('RETAILFLOW_STAGING_TLS_CERT_VERSION')
param tlsKeyVersion = readEnvironmentVariable('RETAILFLOW_STAGING_TLS_KEY_VERSION')
