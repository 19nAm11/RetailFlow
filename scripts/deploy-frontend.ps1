#requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)][guid]$SubscriptionId,
    [Parameter(Mandatory)][ValidatePattern('^[a-z0-9-]{1,52}$')][string]$StaticSiteName,
    [Parameter(Mandatory)][uri]$Issuer,
    [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9_-]+$')][string]$ClientId,
    [Parameter(Mandatory)][string]$Audience,
    [string]$Gitleaks = 'gitleaks',
    [string]$Swa = 'swa',
    [switch]$Publish
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$group = 'rg-retailflow-demo'
$root = Split-Path -Parent $PSScriptRoot
$frontend = Join-Path $root 'frontend'
$artifact = Join-Path $frontend 'dist'
$cloudCheck = Join-Path $frontend 'scripts/check-azure-host.mjs'

if (!$Issuer.IsAbsoluteUri -or $Issuer.Scheme -ne 'https' -or !$Issuer.IsDefaultPort -or
    $Issuer.UserInfo -or $Issuer.Query -or $Issuer.Fragment -or $Issuer.AbsolutePath -ne '/' -or
    !$Issuer.OriginalString.EndsWith('/')) { throw 'Use the exact HTTPS Auth0 issuer with its trailing slash.' }

$site = az staticwebapp show --subscription $SubscriptionId --resource-group $group --name $StaticSiteName `
    --query '{hostname:defaultHostname,sku:sku.name}' --only-show-errors -o json | ConvertFrom-Json
if ($site.sku -ne 'Standard' -or $site.hostname -cnotmatch '^[a-z0-9.-]+\.azurestaticapps\.net$') {
    throw 'The selected existing Static Web App must be the approved Standard demo site.'
}
$origin = "https://$($site.hostname)"
$apiRevision = az containerapp show --subscription $SubscriptionId --resource-group $group --name rf-demo-api `
    --query '{id:id,latest:properties.latestRevisionName,ready:properties.latestReadyRevisionName,ingress:properties.configuration.ingress}' `
    --only-show-errors -o json | ConvertFrom-Json
if ($apiRevision.ready -cnotmatch '^rf-demo-api--[a-z0-9-]+$' -or $apiRevision.latest -cne $apiRevision.ready) {
    throw 'The demo API must have a ready current revision before the frontend release.'
}
$apiId = "/subscriptions/$SubscriptionId/resourceGroups/$group/providers/Microsoft.App/containerApps/rf-demo-api"
$ingress = $apiRevision.ingress
if ($apiRevision.id -ne $apiId -or $ingress.external -ne $true -or $ingress.allowInsecure -ne $false -or
    $ingress.transport -notin @('auto', 'http', 'http2') -or $ingress.targetPort -ne 8080 -or
    $ingress.additionalPortMappings -or $ingress.fqdn -cnotmatch '^rf-demo-api\.[a-z0-9.-]+\.azurecontainerapps\.io$') {
    throw 'The demo API requires the approved HTTPS linked ingress with no additional ports.'
}
$siteId = "/subscriptions/$SubscriptionId/resourceGroups/$group/providers/Microsoft.Web/staticSites/$StaticSiteName"
$backends = az rest --method get --only-show-errors -o json `
    --url "https://management.azure.com$siteId/linkedBackends?api-version=2026-03-15" | ConvertFrom-Json
$link = @($backends.value)
if ($backends.nextLink -or $link.Count -ne 1 -or $link[0].properties.backendResourceId -ne $apiId -or
    $link[0].properties.provisioningState -ne 'Succeeded') {
    throw 'The Static Web App must have exactly one ready link to the approved demo API.'
}
$platformAuth = az rest --method get --only-show-errors -o json `
    --url "https://management.azure.com$apiId/authConfigs/current?api-version=2025-07-01" | ConvertFrom-Json
$providers = $platformAuth.properties.identityProviders
$otherProviders = @($providers.PSObject.Properties | Where-Object {
    $_.Name -notin @('azureStaticWebApps', 'customOpenIdConnectProviders') -and
    ($_.Value.enabled -eq $true -or ($_.Value.registration -and $_.Value.enabled -ne $false))
})
if ($platformAuth.properties.platform.enabled -ne $true -or
    $platformAuth.properties.globalValidation.unauthenticatedClientAction -cnotin @('Return401', 'Return403') -or
    $platformAuth.properties.httpSettings.requireHttps -eq $false -or
    [string]::IsNullOrWhiteSpace($providers.azureStaticWebApps.registration.clientId) -or
    $platformAuth.properties.globalValidation.excludedPaths -or $providers.azureStaticWebApps.enabled -ne $true -or
    $otherProviders.Count -or $providers.customOpenIdConnectProviders.PSObject.Properties.Name) {
    throw 'The demo API must require platform authentication through only the linked Static Web App.'
}
$apiOrigin = "https://$($ingress.fqdn)"
$apiQuery = "properties.template.containers[?name=='api'].{bindings:env[?name=='Deployment__Profile' || name=='Authentication__Authority' || name=='Authentication__Audience' || name=='Deployment__IngressProxyCidrs' || name=='ASPNETCORE_HTTP_PORTS' || name=='ASPNETCORE_HTTPS_PORTS'].{name:name,value:value},probes:probes[].{type:type,scheme:httpGet.scheme,path:httpGet.path,port:httpGet.port}}"
$container = az containerapp revision show --subscription $SubscriptionId --resource-group $group --name rf-demo-api `
    --revision $apiRevision.ready `
    --query $apiQuery --only-show-errors -o json | ConvertFrom-Json
$bindings = $container.bindings
$peers = @($bindings | Where-Object name -CEQ 'Deployment__IngressProxyCidrs')
if (@($container).Count -ne 1 -or $peers.Count -ne 1 -or [string]::IsNullOrWhiteSpace($peers[0].value)) {
    throw 'The demo API requires a linked revision with explicit ingress peers.'
}
foreach ($type in 'Startup', 'Liveness', 'Readiness') {
    $probe = @($container.probes | Where-Object type -EQ $type)
    $path = if ($type -eq 'Readiness') { '/health/ready' } else { '/health/live' }
    if ($probe.Count -ne 1 -or $probe[0].port -ne 8081 -or $probe[0].scheme -ne 'HTTPS' -or $probe[0].path -cne $path) {
        throw 'The demo API requires private HTTPS probes on port 8081.'
    }
}
$expected = @{
    ASPNETCORE_HTTP_PORTS = '8080'
    ASPNETCORE_HTTPS_PORTS = '8081'
    Deployment__Profile = 'demo'
    Authentication__Authority = $Issuer.OriginalString
    Authentication__Audience = $Audience
}
foreach ($key in $expected.Keys) {
    $binding = @($bindings | Where-Object name -CEQ $key)
    if ($binding.Count -ne 1 -or $binding[0].value -cne $expected[$key]) {
        throw "The demo API $key is missing, duplicated or does not match the frontend release settings."
    }
}
$discovery = Invoke-RestMethod "${Issuer}.well-known/openid-configuration" -MaximumRedirection 0 -TimeoutSec 15
if ($discovery.issuer -cne $Issuer.OriginalString -or 'S256' -notin $discovery.code_challenge_methods_supported) {
    throw 'Auth0 discovery does not match the exact issuer and PKCE contract.'
}
foreach ($endpoint in $discovery.authorization_endpoint, $discovery.token_endpoint, $discovery.end_session_endpoint) {
    if (!$endpoint -or ([uri]$endpoint).GetLeftPart([UriPartial]::Authority) -cne $Issuer.GetLeftPart([UriPartial]::Authority)) {
        throw 'Auth0 must advertise sign-in, token exchange and logout on the configured issuer origin.'
    }
}

$settings = @{
    VITE_PUBLIC_SITE_URL = $origin
    VITE_API_BASE_URL = '/api/v1'
    VITE_OIDC_PROVIDER = 'auth0'
    VITE_OIDC_ISSUER = $Issuer.OriginalString
    VITE_OIDC_CLIENT_ID = $ClientId
    VITE_OIDC_AUDIENCE = $Audience
    VITE_DEMO_MODE = 'false'
    SWA_CLI_DEPLOYMENT_TOKEN = $null
}
$previous = @{}
foreach ($key in $settings.Keys) {
    $previous[$key] = [Environment]::GetEnvironmentVariable($key, 'Process')
    [Environment]::SetEnvironmentVariable($key, $settings[$key], 'Process')
}
Push-Location $frontend
try {
    npm ci --include=dev
    npm run build:azure
    if ((& $Gitleaks version) -notmatch '^8\.30\.1$') { throw 'Use the reviewed Gitleaks 8.30.1 scanner.' }
    & $Gitleaks dir $artifact --config (Join-Path $root '.gitleaks.toml') --redact=100 --no-banner
    node $cloudCheck $origin preflight $apiOrigin
    if (!$Publish) {
        Write-Host "Build, scan and hosted preflight passed for $origin."
        return
    }

    if ((& $Swa --version) -notmatch '^2\.1\.0$') { throw 'Use the reviewed Azure Static Web Apps CLI 2.1.0.' }
    $token = az staticwebapp secrets list --subscription $SubscriptionId --resource-group $group --name $StaticSiteName `
        --query properties.apiKey --only-show-errors -o tsv
    if (!$token) { throw 'The deployment credential was unavailable.' }
    try {
        $env:SWA_CLI_DEPLOYMENT_TOKEN = $token
        & $Swa deploy $artifact --swa-config-location $artifact --env production
    } finally {
        Remove-Item Env:SWA_CLI_DEPLOYMENT_TOKEN -ErrorAction SilentlyContinue
        $token = $null
    }
    node $cloudCheck $origin verify $apiOrigin
} finally {
    Pop-Location
    foreach ($key in $previous.Keys) { [Environment]::SetEnvironmentVariable($key, $previous[$key], 'Process') }
}
