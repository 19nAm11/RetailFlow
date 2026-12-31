# Helpers for the manual tenant-only publishers. No Azure CLI registry or subscription commands.

function Get-TenantAccessToken([guid]$Tenant, [string]$Resource) {
    try {
        $reply = az account get-access-token --tenant $Tenant --resource $Resource `
            --query '{token:accessToken,tenant:tenant}' --only-show-errors --output json 2>$null | ConvertFrom-Json
        if ([guid]$reply.tenant -ne $Tenant -or [string]::IsNullOrWhiteSpace($reply.token)) {
            throw 'Unexpected token response.'
        }
        ConvertTo-SecureString $reply.token -AsPlainText
    } catch {
        throw "Could not obtain a token for $Resource from the expected tenant."
    } finally {
        $reply = $null
    }
}

function Invoke-AcrHttp {
    param([string]$Method, [uri]$Uri, [securestring]$Token, [hashtable]$Form, [string]$Json)
    $request = @{
        Uri=$Uri; Method=$Method; MaximumRedirection=0; SkipHttpErrorCheck=$true
        TimeoutSec=30; ErrorAction='Stop'; Verbose=$false; Debug=$false
    }
    if ($Token) { $request.Authentication='Bearer'; $request.Token=$Token }
    if ($Form) { $request.ContentType='application/x-www-form-urlencoded'; $request.Body=$Form }
    if ($Json) { $request.ContentType='application/json'; $request.Body=$Json }
    try { Invoke-WebRequest @request }
    catch { throw "Publication HTTP transport failed ($Method to $($Uri.Host))." }
    finally { $request.Clear() }
}

function Read-AcrJson($Response, [string]$Operation) {
    if ($Response.StatusCode -ne 200) { throw "$Operation failed (HTTP $($Response.StatusCode))." }
    try { $Response.Content | ConvertFrom-Json -ErrorAction Stop }
    catch { throw "$Operation returned invalid JSON." }
}

function New-TenantRegistry([guid]$Subscription, [guid]$Tenant, [string]$Group, [string]$Name) {
    $id = "/subscriptions/$Subscription/resourceGroups/$Group/providers/Microsoft.ContainerRegistry/registries/$Name"
    $arm = 'https://management.azure.com'
    $api = '2025-11-01'
    $armToken = Get-TenantAccessToken $Tenant "$arm/"
    $entra = $null
    $form = @{}
    try {
        $response = Invoke-AcrHttp -Method GET -Uri "$arm${id}?api-version=$api" -Token $armToken
        $registry = Read-AcrJson $response 'Read exact staging registry metadata'
        $server = "$Name.azurecr.io"
        if ($registry.id -ne $id -or $registry.name -cne $Name -or
            $registry.properties.loginServer -cne $server -or $registry.properties.adminUserEnabled -isnot [bool] -or
            $registry.properties.adminUserEnabled -or $registry.properties.roleAssignmentMode -cne 'LegacyRegistryPermissions') {
            throw 'Expected the exact staging registry with admin authentication disabled and classic registry RBAC.'
        }
        $entra = Get-TenantAccessToken $Tenant 'https://containerregistry.azure.net'
        $form = @{grant_type='access_token'; service=$server; tenant=$Tenant.ToString()}
        $form.access_token = ConvertFrom-SecureString $entra -AsPlainText
        $response = Invoke-AcrHttp -Method POST -Uri "https://$server/oauth2/exchange" -Form $form
        $token = Read-AcrJson $response 'Exchange Entra token for ACR refresh token'
        if ([string]::IsNullOrWhiteSpace($token.refresh_token)) { throw 'ACR did not issue a refresh token.' }
        [pscustomobject]@{
            id=$id; loginServer=$server; armToken=$armToken; armUrl="$arm$id"; api=$api
            subscription=$Subscription; resourceGroup=$Group
            refreshToken=(ConvertTo-SecureString $token.refresh_token -AsPlainText)
        }
    } catch {
        $armToken.Dispose()
        throw
    } finally {
        $form.Clear()
        if ($entra) { $entra.Dispose() }
        $token = $null
        $response = $null
    }
}

function Connect-TenantRegistryDocker($Registry) {
    try {
        $password = ConvertFrom-SecureString $Registry.refreshToken -AsPlainText
        $password | docker login --username 00000000-0000-0000-0000-000000000000 --password-stdin $Registry.loginServer 2>$null | Out-Null
    } catch { throw 'Docker login with the ACR refresh token failed.' }
    finally { $password = $null }
}

function Get-AcrMetadataToken($Registry, [string]$Repository) {
    $form = @{ grant_type='refresh_token'; service=$Registry.loginServer
        scope="repository:${Repository}:metadata_read,metadata_write" }
    try {
        $form.refresh_token = ConvertFrom-SecureString $Registry.refreshToken -AsPlainText
        $response = Invoke-AcrHttp -Method POST -Uri "https://$($Registry.loginServer)/oauth2/token" -Form $form
        $token = Read-AcrJson $response 'Exchange ACR token for repository metadata access'
        if ([string]::IsNullOrWhiteSpace($token.access_token)) { throw 'ACR did not issue a repository token.' }
        ConvertTo-SecureString $token.access_token -AsPlainText
    } finally {
        $form.Clear()
        $token = $null
        $response = $null
    }
}

function Get-AcrMetadataUri($Registry, [string]$Repository, [string]$Reference, [switch]$Manifest) {
    $kind = if ($Manifest) { '_manifests' } else { '_tags' }
    "https://$($Registry.loginServer)/acr/v1/$Repository/$kind/$([uri]::EscapeDataString($Reference))?api-version=2021-07-01"
}

function Read-AcrMetadata($Registry, [string]$Repository, [string]$Reference, [securestring]$Token,
                          [switch]$Manifest, [switch]$AllowMissing) {
    $response = Invoke-AcrHttp -Method GET -Uri (Get-AcrMetadataUri $Registry $Repository $Reference -Manifest:$Manifest) -Token $Token
    if ($AllowMissing -and $response.StatusCode -eq 404) { return }
    $result = Read-AcrJson $response 'Read ACR artifact metadata'
    $item = if ($Manifest) { $result.manifest } else { $result.tag }
    if ($result.registry -cne $Registry.loginServer -or $result.imageName -cne $Repository -or
        $item.digest -cnotmatch '^sha256:[0-9a-f]{64}$' -or (!$Manifest -and $item.name -cne $Reference)) {
        throw 'Unexpected ACR artifact metadata.'
    }
    $item
}

function Set-AcrMetadataLock($Registry, [string]$Repository, [string]$Reference, [string]$Digest,
                             [securestring]$Token, [switch]$Manifest) {
    $before = Read-AcrMetadata $Registry $Repository $Reference $Token -Manifest:$Manifest
    if ($before.digest -cne $Digest) { throw 'Refusing to lock ACR metadata for a different digest.' }
    $response = Invoke-AcrHttp -Method PATCH -Uri (Get-AcrMetadataUri $Registry $Repository $Reference -Manifest:$Manifest) `
        -Token $Token -Json '{"writeEnabled":false,"deleteEnabled":false}'
    if ($response.StatusCode -ne 200) {
        throw "ACR metadata lock failed (HTTP $($response.StatusCode)). No verified publication receipt will be written."
    }
    $after = Read-AcrMetadata $Registry $Repository $Reference $Token -Manifest:$Manifest
    if ($after.digest -cne $Digest -or $after.changeableAttributes.writeEnabled -isnot [bool] -or
        $after.changeableAttributes.deleteEnabled -isnot [bool] -or
        $after.changeableAttributes.writeEnabled -or $after.changeableAttributes.deleteEnabled) {
        throw 'ACR digest or write/delete lock verification failed.'
    }
}

function Import-AcrImageNoForce($Registry, [string]$Repository, [string]$Digest, [string]$Tag,
                                [securestring]$MetadataToken) {
    $json = @{
        source = @{ resourceId=$Registry.id; sourceImage="$Repository@$Digest" }
        targetTags = @("${Repository}:$Tag")
        mode = 'NoForce'
    } | ConvertTo-Json -Depth 4 -Compress
    $response = Invoke-AcrHttp -Method POST -Uri "$($Registry.armUrl)/importImage?api-version=$($Registry.api)" `
        -Token $Registry.armToken -Json $json
    if ($response.StatusCode -eq 200) { return 'arm-confirmed' }
    if ($response.StatusCode -ne 202) { throw "ACR NoForce import refused or failed (HTTP $($response.StatusCode))." }

    $async = [string](@($response.Headers['Azure-AsyncOperation'])[0])
    $location = if ($async) { $async } else { [string](@($response.Headers['Location'])[0]) }
    $poll = $null
    $subscription = [regex]::Escape([string]$Registry.subscription)
    $group = [regex]::Escape($Registry.resourceGroup)
    $operationPath = "^/subscriptions/$subscription(?:/resourceGroups/$group)?/providers/Microsoft\.ContainerRegistry/(?:locations/[^/]+/)?operation(?:Results|Statuses)/[^/]+(?:/[^/]+)?/?$"
    if (![uri]::TryCreate($location, [UriKind]::Absolute, [ref]$poll) -or $poll.Scheme -ne 'https' -or
        $poll.Host -ne 'management.azure.com' -or !$poll.IsDefaultPort -or $poll.UserInfo -or $poll.Fragment -or
        $poll.AbsolutePath -notmatch $operationPath) {
        throw 'ACR returned an unexpected import operation URL. Verify the result before retrying.'
    }
    $stopAt = [DateTimeOffset]::UtcNow.AddMinutes(5)
    do {
        $result = Invoke-AcrHttp -Method GET -Uri $poll -Token $Registry.armToken
        if ($result.StatusCode -eq 403) {
            # An accepted import can be visible in ACR even when its ARM operation URL has a wider scope.
            do {
                $observed = Read-AcrMetadata $Registry $Repository $Tag $MetadataToken -AllowMissing
                if ($observed) {
                    if ($observed.digest -cne $Digest) { throw 'ACR NoForce destination was claimed by a different digest.' }
                    return 'registry-observed'
                }
                Start-Sleep -Seconds 5
            } while ([DateTimeOffset]::UtcNow -lt $stopAt)
            throw 'Cannot verify the accepted ACR import from registry metadata. Hold publication and reconcile the destination tag.'
        }
        if ($result.StatusCode -in 200,204) {
            if (!$async -and ($result.StatusCode -eq 204 -or [string]::IsNullOrWhiteSpace($result.Content))) {
                return 'arm-confirmed'
            }
            $state = (Read-AcrJson $result 'Check ACR import completion').status
            if ($state -eq 'Succeeded' -or (!$state -and !$async)) { return 'arm-confirmed' }
            if ($state -notin 'InProgress','Running','Accepted','Creating') { throw 'ACR import did not succeed.' }
        } elseif ($result.StatusCode -ne 202) {
            throw "Cannot verify ACR import completion (HTTP $($result.StatusCode)). Hold publication and review the registry operation."
        }
        Start-Sleep -Seconds 5
    } while ([DateTimeOffset]::UtcNow -lt $stopAt)
    throw 'ACR import did not finish within the verification window.'
}
