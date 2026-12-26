targetScope = 'resourceGroup'

@allowed(['staging', 'demo'])
param targetProfile string

@description('Use the same region selected for the Container Apps environment in foundation.bicep.')
param location string = resourceGroup().location

@allowed(['bootstrap', 'verified-internal', 'link-demo', 'linked-demo'])
@description('Verify initialization before starting runtimes. Only linked-demo enables trusted HTTPS forwarding.')
param phase string = 'bootstrap'

@minLength(64)
@maxLength(64)
@description('SHA-256 digest without the sha256: prefix of the reviewed image in retailflow-api.')
param apiDigest string

@minLength(64)
@maxLength(64)
@description('SHA-256 digest without the sha256: prefix of the reviewed image in retailflow-worker.')
param workerDigest string

@minLength(64)
@maxLength(64)
@description('SHA-256 digest without the sha256: prefix of the reviewed runner in retailflow-migration.')
param migrationDigest string

@minLength(1)
@description('Exact HTTPS issuer from hosted OIDC discovery, including any trailing slash.')
param authIssuer string

@minLength(1)
param authAudience string

param adminMfaTimestampClaim string = ''

@minLength(32)
@maxLength(32)
param tlsCertVersion string
@minLength(32)
@maxLength(32)
param tlsKeyVersion string
param demoLinkName string = ''
param demoIngressProxyCidrs string = ''

@minLength(1)
@description('Verified probe peer CIDRs. They must match the hosted probe boundary, not the public ingress.')
param readinessAllowedNetworks string[]

@minValue(0)
@maxValue(1)
param apiMinReplicas int = 0

var prefix = 'rf-demo'
var suffix = uniqueString(resourceGroup().id)
var staging = resourceGroup().name == 'rg-retailflow-${targetProfile}' ? targetProfile == 'staging' : fail('Workload profile and target group differ.')
var demo = resourceGroup().name == 'rg-retailflow-demo'
var externalDemo = (phase == 'link-demo' || phase == 'linked-demo') ? (demo ? true : fail('Linking requires the demo resource group.')) : false
var deployRuntimes = phase == 'verified-internal' || externalDemo
var deploymentProfile = staging ? 'staging' : 'demo'
var tags = { application: 'RetailFlow', environment: deploymentProfile, managedBy: 'bicep' }

resource environment 'Microsoft.App/managedEnvironments@2025-07-01' existing = {
  name: '${prefix}-aca'
}

resource registry 'Microsoft.ContainerRegistry/registries@2025-11-01' existing = {
  name: 'rfdemo${suffix}'
}

resource vault 'Microsoft.KeyVault/vaults@2024-11-01' existing = {
  name: '${prefix}-${suffix}'
}

resource postgres 'Microsoft.DBforPostgreSQL/flexibleServers@2025-08-01' existing = {
  name: '${prefix}-pg-${suffix}'
}

resource apiIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' existing = {
  name: '${prefix}-api'
}

resource workerIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' existing = {
  name: '${prefix}-worker'
}

var vaultUri = vault.properties.vaultUri
var registryServer = registry.properties.loginServer
var jobs = [
  {
    name: 'migration'
    repository: 'retailflow-migration'
    digest: migrationDigest
    secret: 'retailflow-migration-password'
    secretEnv: 'PGPASSWORD'
    arguments: []
    timeout: 360
  }
  {
    name: 'topology'
    repository: 'retailflow-worker'
    digest: workerDigest
    secret: 'retailflow-topology-amqp'
    secretEnv: 'Messaging__ConnectionUri'
    arguments: ['declare-topology']
    timeout: 90
  }
]

resource jobIdentities 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' existing = [for job in jobs: {
  name: '${prefix}-${job.name}'
}]

resource initialization 'Microsoft.App/jobs@2025-07-01' = [for (job, index) in jobs: {
  name: '${prefix}-${job.name}'
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: { '${jobIdentities[index].id}': {} }
  }
  properties: {
    environmentId: environment.id
    workloadProfileName: 'Consumption'
    configuration: {
      triggerType: 'Manual'
      replicaTimeout: job.timeout
      replicaRetryLimit: 0
      manualTriggerConfig: { parallelism: 1, replicaCompletionCount: 1 }
      identitySettings: [{ identity: jobIdentities[index].id, lifecycle: 'None' }]
      registries: [{ server: registryServer, identity: jobIdentities[index].id }]
      secrets: [{ name: 'credential', keyVaultUrl: uri(vaultUri, 'secrets/${job.secret}'), identity: jobIdentities[index].id }]
    }
    template: {
      containers: [
        {
          name: job.name
          image: '${registryServer}/${job.repository}@sha256:${job.digest}'
          args: job.arguments
          env: concat([{ name: job.secretEnv, secretRef: 'credential' }], job.name == 'migration' ? [
            { name: 'PGHOST', value: postgres.properties.fullyQualifiedDomainName }
            { name: 'PGPORT', value: '5432' }
            { name: 'PGDATABASE', value: 'retailflow' }
            { name: 'PGUSER', value: 'retailflow_migrator' }
            { name: 'PGCONNECT_TIMEOUT', value: '10' }
            { name: 'PGAPPNAME', value: 'retailflow-migration' }
            { name: 'PGSSLMODE', value: 'verify-full' }
            { name: 'PGSSLROOTCERT', value: 'system' }
          ] : [
            { name: 'DOTNET_ENVIRONMENT', value: 'Production' }
            { name: 'Deployment__Profile', value: deploymentProfile }
          ])
          resources: { cpu: json('0.5'), memory: '1Gi' }
        }
      ]
    }
  }
}]

var readinessEnv = [for (network, index) in readinessAllowedNetworks: {
  name: 'Readiness__AllowedNetworks__${index}'
  value: network
}]

var tlsVolume = [
  { secretRef: 'tls-cert', path: 'certificate.pem' }
  { secretRef: 'tls-key', path: 'private-key.pem' }
]
var tlsMount = '/run/${deploymentProfile}-tls'
var linked = demo && phase == 'linked-demo'

// Read the existing platform link before a revision can accept forwarded HTTPS.
module linkGuard 'demo-link.bicep' = if (linked) {
  name: 'demo-link-${uniqueString(deployment().name)}'
  params: {
    linkName: demoLinkName
    ingressProxyCidrs: demoIngressProxyCidrs
  }
}

resource api 'Microsoft.App/containerApps@2025-07-01' = if (deployRuntimes) {
  name: '${prefix}-api'
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: { '${apiIdentity.id}': {} }
  }
  properties: {
    environmentId: environment.id
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'
      maxInactiveRevisions: 5
      // External here means reachable from the private staging VNet. Kestrel terminates TLS.
      ingress: staging ? { external: environment.properties.vnetConfiguration.?internal ?? false, exposedPort: 8443, targetPort: 8080, transport: 'tcp' } : { external: externalDemo, allowInsecure: false, targetPort: 8080, transport: 'http' }
      identitySettings: [{ identity: apiIdentity.id, lifecycle: 'None' }]
      registries: [{ server: registryServer, identity: apiIdentity.id }]
      secrets: [
        { name: 'api-db', keyVaultUrl: uri(vaultUri, 'secrets/retailflow-api-db'), identity: apiIdentity.id }
        { name: 'tls-cert', keyVaultUrl: uri(vaultUri, 'secrets/retailflow-${deploymentProfile}-api-tls-cert/${tlsCertVersion}'), identity: apiIdentity.id }
        { name: 'tls-key', keyVaultUrl: uri(vaultUri, 'secrets/retailflow-${deploymentProfile}-api-tls-key/${tlsKeyVersion}'), identity: apiIdentity.id }
      ]
    }
    template: {
      terminationGracePeriodSeconds: 40
      volumes: [{ name: '${deploymentProfile}-tls', storageType: 'Secret', secrets: tlsVolume }]
      containers: [
        {
          name: 'api'
          image: '${registryServer}/retailflow-api@sha256:${apiDigest}'
          resources: { cpu: json('0.5'), memory: '1Gi' }
          volumeMounts: [{ volumeName: '${deploymentProfile}-tls', mountPath: tlsMount }]
          env: concat([
            { name: 'ASPNETCORE_ENVIRONMENT', value: 'Production' }
            { name: 'DOTNET_ENVIRONMENT', value: 'Production' }
            { name: 'Deployment__Profile', value: deploymentProfile }
            { name: 'Deployment__PostgresHost', value: postgres.properties.fullyQualifiedDomainName }
            { name: 'Database__ConnectionString', secretRef: 'api-db' }
            { name: 'Authentication__Authority', value: authIssuer }
            { name: 'Authentication__Audience', value: authAudience }
            { name: 'Redis__Enabled', value: 'false' }
            { name: 'ASPNETCORE_HTTP_PORTS', value: staging ? '' : '8080' }
            { name: 'ASPNETCORE_HTTPS_PORTS', value: staging ? '8080;8081' : '8081' }
            { name: 'Kestrel__Certificates__Default__Path', value: '${tlsMount}/certificate.pem' }
            { name: 'Kestrel__Certificates__Default__KeyPath', value: '${tlsMount}/private-key.pem' }
          ], linked ? [
            { name: 'Deployment__IngressProxyCidrs', value: linkGuard!.outputs.validatedPeers }
          ] : [], readinessEnv, empty(adminMfaTimestampClaim) ? [] : [
            { name: 'Authentication__AdminMfaTimestampClaim', value: adminMfaTimestampClaim }
          ])
          probes: [
            {
              type: 'Startup'
              httpGet: { path: '/health/live', port: 8081, scheme: 'HTTPS' }
              periodSeconds: 5
              timeoutSeconds: 3
              failureThreshold: 24
            }
            {
              type: 'Liveness'
              httpGet: { path: '/health/live', port: 8081, scheme: 'HTTPS' }
              periodSeconds: 15
              timeoutSeconds: 3
              failureThreshold: 3
            }
            {
              type: 'Readiness'
              httpGet: { path: '/health/ready', port: 8081, scheme: 'HTTPS' }
              periodSeconds: 10
              timeoutSeconds: 5
              failureThreshold: 3
            }
          ]
        }
      ]
      scale: {
        minReplicas: staging ? 1 : apiMinReplicas
        maxReplicas: 1
        rules: staging ? [] : [{ name: 'http', http: { metadata: { concurrentRequests: '10' } } }]
      }
    }
  }
}

resource worker 'Microsoft.App/containerApps@2025-07-01' = if (deployRuntimes) {
  name: '${prefix}-worker'
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: { '${workerIdentity.id}': {} }
  }
  properties: {
    environmentId: environment.id
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'
      maxInactiveRevisions: 5
      identitySettings: [{ identity: workerIdentity.id, lifecycle: 'None' }]
      registries: [{ server: registryServer, identity: workerIdentity.id }]
      secrets: [
        { name: 'worker-db', keyVaultUrl: uri(vaultUri, 'secrets/retailflow-worker-db'), identity: workerIdentity.id }
        { name: 'worker-amqp', keyVaultUrl: uri(vaultUri, 'secrets/retailflow-worker-amqp'), identity: workerIdentity.id }
      ]
    }
    template: {
      terminationGracePeriodSeconds: 40
      containers: [
        {
          name: 'worker'
          image: '${registryServer}/retailflow-worker@sha256:${workerDigest}'
          resources: { cpu: json('0.25'), memory: '0.5Gi' }
          env: [
            { name: 'DOTNET_ENVIRONMENT', value: 'Production' }
            { name: 'Deployment__Profile', value: deploymentProfile }
            { name: 'Deployment__PostgresHost', value: postgres.properties.fullyQualifiedDomainName }
            { name: 'Database__ConnectionString', secretRef: 'worker-db' }
            { name: 'Messaging__ConnectionUri', secretRef: 'worker-amqp' }
          ]
        }
      ]
      scale: { minReplicas: 1, maxReplicas: 1 }
    }
  }
}
