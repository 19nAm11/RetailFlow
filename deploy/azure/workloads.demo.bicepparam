using './workloads.bicep'

param targetProfile = 'demo'

param location = 'eastus2'
param phase = readEnvironmentVariable('RETAILFLOW_DEPLOYMENT_PHASE', 'bootstrap')
param apiDigest = readEnvironmentVariable('RETAILFLOW_API_DIGEST')
param workerDigest = readEnvironmentVariable('RETAILFLOW_WORKER_DIGEST')
param migrationDigest = readEnvironmentVariable('RETAILFLOW_MIGRATION_DIGEST')
param authIssuer = readEnvironmentVariable('RETAILFLOW_AUTH_ISSUER')
param authAudience = readEnvironmentVariable('RETAILFLOW_AUTH_AUDIENCE')
param adminMfaTimestampClaim = readEnvironmentVariable('RETAILFLOW_ADMIN_MFA_CLAIM', '')
param readinessAllowedNetworks = split(readEnvironmentVariable('RETAILFLOW_PROBE_CIDRS'), ',')
param tlsCertVersion = readEnvironmentVariable('RETAILFLOW_DEMO_TLS_CERT_VERSION')
param tlsKeyVersion = readEnvironmentVariable('RETAILFLOW_DEMO_TLS_KEY_VERSION')
param demoLinkName = readEnvironmentVariable('RETAILFLOW_DEMO_LINK_NAME', '')
param demoIngressProxyCidrs = readEnvironmentVariable('RETAILFLOW_DEMO_INGRESS_PROXY_CIDRS', '')
