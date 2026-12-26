targetScope = 'resourceGroup'

@allowed(['registry-publication', 'staging', 'demo'])
@description('One identity per GitHub environment. Deploy staging and demo to distinct resource groups.')
param githubEnvironment string

param location string = resourceGroup().location

var publishesImages = githubEnvironment == 'registry-publication'
var deploysApps = !publishesImages && resourceGroup().name == 'rg-retailflow-${githubEnvironment}'
var federationEnabled = publishesImages || deploysApps
// Immutable GitHub.com default for this repository. Do not also trust a reusable name-only subject.
var repository = '19nAm11@152762472/RetailFlow@1488021785'
var subject = 'repo:${repository}:environment:${githubEnvironment}'
var registryName = 'rfdemo${uniqueString(resourceGroup().id)}'
var appNames = ['rf-demo-api', 'rf-demo-worker']
var publisherRoleIds = [
  '8311e382-0749-4cb8-b61a-304f252e45ec' // AcrPush
  '577a9874-89fd-4f24-9dbd-b5034d0ad23a' // Container Registry Data Importer and Data Reader
]

resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'rf-github-${githubEnvironment}'
  location: location
  tags: { application: 'RetailFlow', githubEnvironment: githubEnvironment, managedBy: 'bicep' }
}

resource credential 'Microsoft.ManagedIdentity/userAssignedIdentities/federatedIdentityCredentials@2023-01-31' = if (federationEnabled) {
  parent: identity
  name: 'github-environment'
  properties: {
    issuer: 'https://token.actions.githubusercontent.com'
    audiences: ['api://AzureADTokenExchange']
    subject: subject
  }
}

resource registry 'Microsoft.ContainerRegistry/registries@2025-11-01' existing = {
  name: registryName
}

resource publisherRoles 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for role in publisherRoleIds: if (publishesImages) {
  name: guid(registry.id, identity.id, role)
  scope: registry
  properties: {
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', role)
  }
}]

resource releaseRole 'Microsoft.Authorization/roleDefinitions@2022-04-01' = if (deploysApps) {
  name: guid(resourceGroup().id, githubEnvironment, 'retailflow-release-role')
  properties: {
    roleName: 'RetailFlow ${githubEnvironment} revision update (${uniqueString(resourceGroup().id)})'
    description: 'Update existing RetailFlow Container Apps and read their revisions. Assign only at individual app scope.'
    type: 'CustomRole'
    assignableScopes: [resourceGroup().id]
    permissions: [
      {
        actions: [
          'Microsoft.App/containerApps/read'
          'Microsoft.App/containerApps/write'
          'Microsoft.App/containerApps/revisions/read'
        ]
        notActions: []
        dataActions: []
        notDataActions: []
      }
    ]
  }
}

resource apps 'Microsoft.App/containerApps@2025-07-01' existing = [for name in appNames: {
  name: name
}]

resource releaseGrants 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for (name, index) in appNames: if (deploysApps) {
  name: guid(apps[index].id, identity.id, releaseRole.id)
  scope: apps[index]
  properties: {
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: releaseRole.id
  }
}]

var deploysStaging = deploysApps && githubEnvironment == 'staging'
var stagingJobs = ['rf-demo-migration', 'rf-demo-staging-smoke']

resource stageJobs 'Microsoft.App/jobs@2025-07-01' existing = [for name in stagingJobs: { name: name }]
resource stageEnvironment 'Microsoft.App/managedEnvironments@2025-07-01' existing = { name: 'rf-demo-aca' }

resource stageJobRole 'Microsoft.Authorization/roleDefinitions@2022-04-01' = if (deploysStaging) {
  name: guid(resourceGroup().id, 'retailflow-staging-job-start')
  properties: {
    roleName: 'RetailFlow staging job runner (${uniqueString(resourceGroup().id)})'
    description: 'Start and inspect the existing migration and smoke jobs at individual job scope.'
    type: 'CustomRole'
    assignableScopes: [resourceGroup().id]
    permissions: [{ actions: [
      'Microsoft.App/jobs/read'
      'Microsoft.App/jobs/start/action'
      'Microsoft.App/jobs/executions/read'
      'Microsoft.App/jobs/execution/read'
    ] }]
  }
}

resource stageJobGrants 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for (name, index) in stagingJobs: if (deploysStaging) {
  name: guid(stageJobs[index].id, identity.id, stageJobRole.id)
  scope: stageJobs[index]
  properties: { principalId: identity.properties.principalId, principalType: 'ServicePrincipal', roleDefinitionId: stageJobRole.id }
}]

resource stageEnvironmentRole 'Microsoft.Authorization/roleDefinitions@2022-04-01' = if (deploysStaging) {
  name: guid(resourceGroup().id, 'retailflow-staging-environment-read')
  properties: {
    roleName: 'RetailFlow staging environment reader (${uniqueString(resourceGroup().id)})'
    description: 'Verify the staging environment is internal before rolling workloads.'
    type: 'CustomRole'
    assignableScopes: [resourceGroup().id]
    permissions: [{ actions: ['Microsoft.App/managedEnvironments/read'] }]
  }
}

resource stageEnvironmentGrant 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (deploysStaging) {
  name: guid(stageEnvironment.id, identity.id, stageEnvironmentRole.id)
  scope: stageEnvironment
  properties: { principalId: identity.properties.principalId, principalType: 'ServicePrincipal', roleDefinitionId: stageEnvironmentRole.id }
}

output clientId string = identity.properties.clientId
output tenantId string = identity.properties.tenantId
output subscriptionId string = subscription().subscriptionId
output federatedSubject string = federationEnabled ? subject : ''
