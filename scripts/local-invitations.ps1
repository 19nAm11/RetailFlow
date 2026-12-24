#Requires -Version 7.3
# Local Keycloak only. Setup also reconciles named settings on previously imported realms.
param([ValidatePattern('^invite-[a-z0-9]{3,24}$')][string]$Username)

$ErrorActionPreference = 'Stop'
$stateDirectory = & "$PSScriptRoot/local-secret-store.ps1"
$settings = ConvertFrom-StringData (Get-Content -LiteralPath (Join-Path $stateDirectory '.env') -Raw)
$template = Get-Content -LiteralPath "$PSScriptRoot/../config/keycloak/retailflow-dev-realm.json" -Raw | ConvertFrom-Json
$admin = Invoke-RestMethod 'https://localhost:8443/realms/master/protocol/openid-connect/token' -MaximumRedirection 0 -Method Post -Body @{
    client_id = 'admin-cli'
    grant_type = 'password'
    username = 'retailflow-bootstrap'
    password = $settings.KC_BOOTSTRAP_ADMIN_PASSWORD
}
$token = ConvertTo-SecureString $admin.access_token -AsPlainText -Force

function Invoke-LocalRealm([string]$Path, [string]$Method = 'Get', $Payload = $null) {
    $request = @{
        Uri = "https://localhost:8443/admin/realms/retailflow-dev$Path"
        Authentication = 'Bearer'
        Token = $token
        Method = $Method
        MaximumRedirection = 0
        ContentType = 'application/json'
    }
    if ($null -ne $Payload) { $request.Body = ConvertTo-Json -InputObject $Payload -Depth 8 -Compress }
    Invoke-RestMethod @request
}

$realm = Invoke-LocalRealm ''
$client = (Invoke-LocalRealm '/clients?clientId=retailflow-web-local')[0]
$defaults = Invoke-LocalRealm '/default-groups'
if ($realm.realm -cne 'retailflow-dev' -or $realm.registrationAllowed -or
    $realm.sslRequired -ine 'all' -or '/retailflow-invited' -cin $defaults.path -or
    ($realm.smtpServer.host -and $realm.smtpServer.host -cne 'mailpit') -or
    $client.clientId -cne 'retailflow-web-local' -or !$client.publicClient -or !$client.standardFlowEnabled -or
    $client.directAccessGrantsEnabled -or $client.implicitFlowEnabled -or $client.serviceAccountsEnabled -or
    ($client.redirectUris -join ';') -cne 'https://localhost:5173/auth/callback' -or
    ($client.webOrigins -join ';') -cne 'https://localhost:5173' -or
    $client.attributes.'post.logout.redirect.uris' -cne 'https://localhost:5173/signed-out' -or
    $client.attributes.'pkce.code.challenge.method' -cne 'S256') {
    throw 'Unexpected local realm, client or mail settings. Check the development configuration.'
}

if ($Username) {
    if ($realm.smtpServer.host -cne 'mailpit' -or $realm.smtpServer.port -ne '1025' -or
        !$realm.bruteForceProtected -or $realm.duplicateEmailsAllowed -or !$realm.resetPasswordAllowed) {
        throw 'Run Setup first.'
    }
    # Create only. Never change credentials or group assignments of existing users.
    $actions = @('VERIFY_EMAIL', 'UPDATE_PROFILE', 'UPDATE_PASSWORD')
    Invoke-LocalRealm '/users' Post @{
        username = $Username
        enabled = $true
        email = "$Username@retailflow.invalid"
        emailVerified = $false
        groups = @('/retailflow-invited')
        requiredActions = $actions
    }
    $user = (Invoke-LocalRealm "/users?exact=true&username=$Username")[0]
    if (!$user.id -or $user.email -cne "$Username@retailflow.invalid") { throw 'Invitation identity mismatch.' }
    Invoke-LocalRealm "/users/$($user.id)/execute-actions-email?lifespan=1800" Put $actions
    Write-Host 'Open the local inbox at http://127.0.0.1:8025 with the private %LOCALAPPDATA%/RetailFlow/local-auth/mailpit-auth credentials.'
    return
}

$update = @{}
foreach ($field in @('smtpServer','resetPasswordAllowed','duplicateEmailsAllowed','editUsernameAllowed',
    'bruteForceProtected','actionTokenGeneratedByAdminLifespan','actionTokenGeneratedByUserLifespan')) {
    $update[$field] = $template.$field
}
Invoke-LocalRealm '' Put $update
$group = Invoke-LocalRealm '/groups?search=retailflow-invited&exact=true'
if (!$group) { Invoke-LocalRealm '/groups' Post $template.groups[0] }
$groupPath = "/clients/$($client.id)"
$mapper = $template.clients[0].protocolMappers | Where-Object protocolMapper -eq 'oidc-group-membership-mapper'
$existing = $client.protocolMappers | Where-Object name -eq $mapper.name
if (!$existing) {
    Invoke-LocalRealm "$groupPath/protocol-mappers/models" Post $mapper
} else {
    foreach ($key in $mapper.config.PSObject.Properties.Name) {
        if ($existing.protocolMapper -cne $mapper.protocolMapper -or $existing.config.$key -cne $mapper.config.$key) {
            throw 'Unexpected local group mapper. Compare the SPA client with the development realm template.'
        }
    }
}
if ('email' -notin $client.defaultClientScopes) {
    $scope = (Invoke-LocalRealm '/client-scopes') | Where-Object name -eq 'email'
    if (!$scope.id) { throw 'Missing built-in email scope.' }
    Invoke-LocalRealm "$groupPath/default-client-scopes/$($scope.id)" Put
}
