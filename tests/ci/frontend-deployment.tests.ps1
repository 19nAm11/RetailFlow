#requires -Version 7.3
$ErrorActionPreference = 'Stop'
$scriptPath = Join-Path $PSScriptRoot '../../scripts/deploy-frontend.ps1'
$release = @{
    SubscriptionId = [guid]'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'
    StaticSiteName = 'retailflow-demo-test'
    Issuer = 'https://issuer.retailflow.test/'
    ClientId = 'fixture-spa'
    Audience = 'fixture-audience'
}
$siteOrigin = 'https://retailflow-fixture.azurestaticapps.net'
$apiHostName = 'rf-demo-api.demo.eastus2.azurecontainerapps.io'
$scope = "/subscriptions/$($release.SubscriptionId)/resourceGroups/rg-retailflow-demo/providers"
$apiId = "$scope/Microsoft.App/containerApps/rf-demo-api"
$fixtureToken = 'local-deployment-canary'
$record = [System.Collections.Generic.List[string]]::new()
$failure = ''

function az {
    if ($args[0] -eq 'rest') {
        $authEndpoint = "https://management.azure.com$apiId/authConfigs/current?api-version=2025-07-01"
        if ($authEndpoint -in $args -and 'get' -in $args) {
            return @{
                properties = @{
                    platform = @{ enabled = $true }
                    httpSettings = @{ requireHttps = $failure -ne 'http-auth' }
                    identityProviders = @{
                        azureStaticWebApps = @{ enabled = $true; registration = @{ clientId = if ($failure -ne 'no-registration') { 'fixture' } } }
                        customOpenIdConnectProviders = @{}
                        azureActiveDirectory = @{ enabled = $failure -eq 'other-provider' }
                    }
                    globalValidation = @{
                        unauthenticatedClientAction = if ($failure -in 'AllowAnonymous','RedirectToLoginPage') { $failure } elseif ($failure -ne 'no-policy') { 'Return401' }
                        excludedPaths = @(if ($failure -eq 'auth-exclusion') { '/api/v1/*' })
                    }
                }
            } | ConvertTo-Json -Compress -Depth 6
        }
        $endpoint = "https://management.azure.com$scope/Microsoft.Web/staticSites/$($release.StaticSiteName)/linkedBackends?api-version=2026-03-15"
        if ($endpoint -notin $args -or 'get' -notin $args) { throw 'Unexpected linked backend request.' }
        $backend = if ($failure -eq 'link') { "$apiId-other" } else { $apiId }
        return @{ value = @(@{ properties = @{ backendResourceId = $backend; provisioningState = 'Succeeded' } }) } | ConvertTo-Json -Compress -Depth 5
    }
    if ($args[0] -eq 'containerapp') {
        if ('rg-retailflow-demo' -notin $args -or 'rf-demo-api' -notin $args) { throw 'Unexpected backend target.' }
        if ($args[1] -eq 'show') {
            $latest = if ($failure -eq 'revision') { 'rf-demo-api--pending' } else { 'rf-demo-api--fixture' }
            return @{
                id = $apiId; latest = $latest; ready = 'rf-demo-api--fixture'
                ingress = @{
                    external = $failure -ne 'internal'; targetPort = 8080; transport = 'http'; fqdn = $apiHostName
                    allowInsecure = $failure -eq 'insecure-ingress'
                }
            } | ConvertTo-Json -Compress -Depth 5
        }
        if ($args[1] -ne 'revision' -or 'rf-demo-api--fixture' -notin $args) { throw 'Unexpected backend revision.' }
        $audience = if ($failure -eq 'binding') { 'staging-audience' } else { $release.Audience }
        $bindings = @(
            @{ name = 'ASPNETCORE_HTTP_PORTS'; value = '8080' }
            @{ name = 'ASPNETCORE_HTTPS_PORTS'; value = '8081' }
            if ($failure -ne 'unlinked') { @{ name = 'Deployment__IngressProxyCidrs'; value = '10.2.2.2/32' } }
            @{ name = 'Deployment__Profile'; value = 'demo' }
            @{ name = 'Authentication__Authority'; value = $release.Issuer }
            @{ name = 'Authentication__Audience'; value = $audience }
        )
        $probes = foreach ($type in 'Startup', 'Liveness', 'Readiness') {
            @{ type = $type; port = 8081; scheme = if ($failure -eq 'plaintext') { 'HTTP' } else { 'HTTPS' }
               path = if ($type -eq 'Readiness') { '/health/ready' } else { '/health/live' } }
        }
        return ConvertTo-Json -InputObject @(@{bindings=$bindings; probes=$probes}) -Depth 5 -Compress
    }
    if ('rg-retailflow-demo' -notin $args -or $release.StaticSiteName -notin $args) { throw 'Unexpected release target.' }
    if ($args[1] -eq 'show') { return '{"hostname":"retailflow-fixture.azurestaticapps.net","sku":"Standard"}' }
    if ($args[1] -ne 'secrets') { throw 'Unexpected Azure operation.' }
    $record.Add('token')
    $fixtureToken
}

function Invoke-RestMethod($Uri, $MaximumRedirection, $TimeoutSec) {
    if ($Uri -ne "$($release.Issuer).well-known/openid-configuration") { throw 'Unexpected discovery request.' }
    @{ issuer = $release.Issuer; code_challenge_methods_supported = @('S256');
        authorization_endpoint = "$($release.Issuer)authorize"; token_endpoint = "$($release.Issuer)oauth/token";
        end_session_endpoint = "$($release.Issuer)oidc/logout" }
}

function npm {
    if ($env:SWA_CLI_DEPLOYMENT_TOKEN -or $env:VITE_API_BASE_URL -cne '/api/v1' -or
        $env:VITE_PUBLIC_SITE_URL -cne $siteOrigin -or $env:VITE_OIDC_PROVIDER -cne 'auth0') { throw 'Unsafe build environment.' }
    if ($args[-1] -eq 'build:azure') { $record.Add('build') }
}

function gitleaks {
    if ($args[0] -eq 'version') { return '8.30.1' }
    if ($env:SWA_CLI_DEPLOYMENT_TOKEN -or '--redact=100' -notin $args) { throw 'Unsafe scan environment.' }
    $record.Add('scan')
    if ($failure -eq 'scan') { throw 'Expected scan failure.' }
}

function swa {
    if ($args[0] -eq '--version') { return '2.1.0' }
    if ($args[0] -ne 'deploy' -or $args[-1] -ne 'production' -or $env:SWA_CLI_DEPLOYMENT_TOKEN -cne $fixtureToken) {
        throw 'Wrong publish operation.'
    }
    $record.Add('publish')
}

function node {
    if ($env:SWA_CLI_DEPLOYMENT_TOKEN -or $args[-3] -ne $siteOrigin -or $args[-1] -ne "https://$apiHostName") { throw 'Unsafe hosted check.' }
    $record.Add($args[-2])
    if ($failure -eq $args[-2]) { throw "Expected $failure failure." }
}

function Assert-Release([string]$Expected, [switch]$Publish) {
    $record.Clear()
    try {
        & $scriptPath @release -Publish:$Publish
        if ($failure) { throw 'An expected failure did not occur.' }
    } catch {
        $expectedError = switch ($failure) {
            'binding' { 'The demo API Authentication__Audience is missing, duplicated or does not match the frontend release settings.' }
            'revision' { 'The demo API must have a ready current revision before the frontend release.' }
            'link' { 'The Static Web App must have exactly one ready link to the approved demo API.' }
            { $_ -in 'insecure-ingress','internal' } { 'The demo API requires the approved HTTPS linked ingress with no additional ports.' }
            { $_ -in 'auth-exclusion','other-provider','AllowAnonymous','RedirectToLoginPage','no-registration','no-policy','http-auth' } {
                'The demo API must require platform authentication through only the linked Static Web App.'
            }
            'unlinked' { 'The demo API requires a linked revision with explicit ingress peers.' }
            'plaintext' { 'The demo API requires private HTTPS probes on port 8081.' }
            default { "Expected $failure failure." }
        }
        if (!$failure -or $_.Exception.Message -cne $expectedError) { throw }
    }
    if (($record -join ',') -cne $Expected -or $env:SWA_CLI_DEPLOYMENT_TOKEN -cne 'ambient-test-canary') {
        throw 'The release sequence or restoration of the parent environment was incorrect.'
    }
}

$previous = $env:SWA_CLI_DEPLOYMENT_TOKEN
try {
    $env:SWA_CLI_DEPLOYMENT_TOKEN = 'ambient-test-canary'
    Assert-Release 'build,scan,preflight'
    $failure = 'binding'
    Assert-Release '' -Publish
    $failure = 'revision'
    Assert-Release '' -Publish
    $failure = 'link'
    Assert-Release '' -Publish
    $failure = 'insecure-ingress'
    Assert-Release '' -Publish
    foreach ($failure in 'internal','auth-exclusion','other-provider','AllowAnonymous','RedirectToLoginPage','no-registration','no-policy','http-auth','unlinked','plaintext') {
        Assert-Release '' -Publish
    }
    $failure = 'scan'
    Assert-Release 'build,scan' -Publish
    $failure = 'preflight'
    Assert-Release 'build,scan,preflight' -Publish
    $failure = 'verify'
    Assert-Release 'build,scan,preflight,token,publish,verify' -Publish
    $failure = ''
    Assert-Release 'build,scan,preflight,token,publish,verify' -Publish
    'Frontend deployment gates and temporary token handling passed.'
} finally {
    [Environment]::SetEnvironmentVariable('SWA_CLI_DEPLOYMENT_TOKEN', $previous, 'Process')
}
