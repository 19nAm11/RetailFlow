#requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)][guid]$SubscriptionId,
    [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9][a-zA-Z0-9.-]*\.[a-zA-Z]{2,}$')][string]$ApiHostname,
    [Parameter(Mandatory)][guid]$StoreId,
    [Parameter(Mandatory)][guid]$OtherStoreId,
    [Parameter(Mandatory)][guid]$ProductId,
    [Parameter(Mandatory)][guid]$SubmissionId
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$group = 'rg-retailflow-staging'
if ([guid]::Empty -in @($SubscriptionId, $StoreId, $OtherStoreId, $ProductId, $SubmissionId) -or $StoreId -eq $OtherStoreId) {
    throw 'Supply nonempty fixture IDs for two distinct staging stores, the product and the submission.'
}

$environment = az containerapp env show --subscription $SubscriptionId -g $group -n rf-demo-aca -o json | ConvertFrom-Json
$api = az containerapp show --subscription $SubscriptionId -g $group -n rf-demo-api -o json | ConvertFrom-Json
$ingress = $api.properties.configuration.ingress
$appEnvironmentId = $api.properties.environmentId ?? $api.properties.managedEnvironmentId
$scope = "/subscriptions/$SubscriptionId/resourceGroups/$group/providers/Microsoft.App"
if ($environment.id -ne "$scope/managedEnvironments/rf-demo-aca" -or $api.id -ne "$scope/containerApps/rf-demo-api" -or
    $environment.properties.publicNetworkAccess -ne 'Disabled' -or $ingress.additionalPortMappings -or
    $environment.tags.environment -ne 'staging' -or $api.tags.environment -ne 'staging' -or
    $environment.properties.vnetConfiguration.internal -ne $true -or $appEnvironmentId -ne $environment.id -or
    $ingress.external -ne $true -or $ingress.transport -ne 'tcp' -or $ingress.exposedPort -ne 8443 -or $ingress.targetPort -ne 8080) {
    throw 'The selected deployment did not match the private staging API contract.'
}
$addresses = [System.Net.Dns]::GetHostAddresses($ApiHostname)
if (!$addresses -or $addresses.Where({ $_.IPAddressToString -ne $environment.properties.staticIp }).Count) {
    throw 'The staging hostname must resolve only to the staging environment address.'
}

$requests = @{
    SkipHttpErrorCheck = $true
    NoProxy = $true
    MaximumRedirection = 0
    TimeoutSec = 15
}
$baseUri = "https://${ApiHostname}:8443"

function Assert-Status($Response, [int[]]$Expected, [string]$Operation) {
    if ([int]$Response.StatusCode -notin $Expected) {
        throw "$Operation returned HTTP $($Response.StatusCode); expected $($Expected -join ' or ')."
    }
}

$live = Invoke-WebRequest "$baseUri/health/live" @requests
Assert-Status $live 200 'Liveness'
if (($live.Content | ConvertFrom-Json).status -ne 'ok') { throw 'Unexpected liveness response.' }
Assert-Status (Invoke-WebRequest "$baseUri/api/v1/users/me" @requests) 401 'Anonymous account read'

$payload = @{ storeId = $StoreId; items = @(@{ productId = $ProductId; quantity = 1 }) } | ConvertTo-Json -Depth 4 -Compress
$headers = @{ 'Idempotency-Key' = "p183-$($SubmissionId.ToString('N'))" }
$create = @{ Method = 'Post'; Headers = $headers; Body = $payload; ContentType = 'application/json' }
Assert-Status (Invoke-WebRequest "$baseUri/api/v1/orders" @requests @create) 401 'Anonymous order creation'

$token = Read-Host -AsSecureString 'Access token from the approved staging OIDC client'
try {
    $requests.Authentication = 'Bearer'
    $requests.Token = $token
    Assert-Status (Invoke-WebRequest "$baseUri/api/v1/users/me" @requests) 200 'Authenticated account read'
    Assert-Status (Invoke-WebRequest "$baseUri/api/v1/stores/$StoreId" @requests) 200 'Authorized store read'
    Assert-Status (Invoke-WebRequest "$baseUri/api/v1/stores/$OtherStoreId" @requests) 403 'Out-of-scope store read'

    Write-Host "Staging submission ID $SubmissionId. Reuse this ID with the same caller and fixture if interrupted."
    $created = Invoke-WebRequest "$baseUri/api/v1/orders" @requests @create
    Assert-Status $created @(200, 201) 'Order reservation or replay'
    $order = $created.Content | ConvertFrom-Json
    $orderId = [guid]$order.id
    if ($orderId -eq [guid]::Empty -or $order.storeId -ne $StoreId -or $order.status -notin @('reserved', 'confirmed') -or
        ($created.StatusCode -eq 201 -and $order.status -ne 'reserved')) {
        throw 'Unexpected reservation result. Check the order and submission before retrying.'
    }

    Write-Host "Staging order ID $orderId. Confirmation follows."
    $closed = Invoke-WebRequest "$baseUri/api/v1/orders/$orderId/confirm" @requests -Method Post
    Assert-Status $closed 200 'Order confirmation'
    if (($closed.Content | ConvertFrom-Json).status -ne 'confirmed') { throw 'Unexpected confirmation result.' }

    $history = Invoke-WebRequest "$baseUri/api/v1/orders/$orderId/events" @requests
    Assert-Status $history 200 'Order history'
    $events = ($history.Content | ConvertFrom-Json).events
    if (($events.eventType -join ',') -cne 'order.reserved,order.confirmed') {
        throw 'Expected exactly one reservation and one confirmation in order history.'
    }
    [pscustomobject]@{ OrderId = $orderId; SubmissionId = $SubmissionId; Status = 'confirmed' }
} finally {
    $requests.Remove('Token')
    $token.Dispose()
}
