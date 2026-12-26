targetScope = 'resourceGroup'

@minLength(1)
param linkName string
@minLength(1)
param ingressProxyCidrs string

resource site 'Microsoft.Web/staticSites@2024-11-01' existing = {
  name: 'rf-demo-web-${uniqueString(resourceGroup().id)}'
}
resource link 'Microsoft.Web/staticSites/linkedBackends@2025-03-01' existing = {
  parent: site
  name: linkName
}
resource api 'Microsoft.App/containerApps@2025-07-01' existing = {
  name: 'rf-demo-api'
}
resource auth 'Microsoft.App/containerApps/authConfigs@2025-07-01' existing = {
  parent: api
  name: 'current'
}

var providers = auth.properties.identityProviders
var validation = auth.properties.globalValidation
var otherProviders = filter(items(any(providers)), p => !contains(['azureStaticWebApps', 'customOpenIdConnectProviders'], p.key))
var activeOthers = filter(otherProviders, p => p.value.?enabled ?? !empty(p.value.?registration ?? {}))
var siteOnly = providers.azureStaticWebApps.enabled == true && !empty(providers.azureStaticWebApps.registration.clientId)
var noAlternatives = empty(providers.?customOpenIdConnectProviders ?? {}) && empty(activeOthers)
var strictAuth = auth.properties.platform.enabled == true && (auth.properties.?httpSettings.?requireHttps ?? true)
var denyAnonymous = contains(['Return401', 'Return403'], validation.unauthenticatedClientAction) && empty(validation.?excludedPaths ?? [])
var ready = toLower(link.properties.backendResourceId) == toLower(api.id) && link.properties.provisioningState == 'Succeeded'
var protectedLink = resourceGroup().name == 'rg-retailflow-demo' && ready && strictAuth && denyAnonymous && siteOnly && noAlternatives

output validatedPeers string = protectedLink ? ingressProxyCidrs : fail('The demo requires a ready Static Web Apps link and exclusive platform authentication.')
