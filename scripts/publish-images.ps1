#requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9]{5,50}$')][string]$RegistryName,
    [Parameter(Mandatory)][string]$ResourceGroup,
    [Parameter(Mandatory)][string]$ScanReportDirectory,
    [guid]$SubscriptionId,
    [AllowEmptyString()][ValidateLength(0,80)]
    [ValidatePattern('^$|^v(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$')]
    [string]$ReleaseTag = '',
    [switch]$StagingRelease,
    [switch]$DatabaseInit,
    [switch]$ManualRegistryPublication
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$requiresStagingRegistry = $DatabaseInit -or $ManualRegistryPublication
if ($DatabaseInit -and ($StagingRelease -or $ReleaseTag)) {
    throw 'Database initialization publication requires the staging registry and a commit SHA tag only.'
}
if ($requiresStagingRegistry -and ($StagingRelease -or
    $RegistryName -cne 'rfdemockmuhabte5aqa' -or $ResourceGroup -cne 'rg-retailflow-staging')) {
    throw 'Manual publication requires the staging registry.'
}
if ($requiresStagingRegistry -and (!$SubscriptionId -or $SubscriptionId -eq [guid]::Empty)) {
    throw 'Manual publication requires the approved staging ACR subscription ID.'
}
$reports = (Resolve-Path -LiteralPath $ScanReportDirectory).Path
$root = Split-Path -Parent $PSScriptRoot

function Set-RegistryLock([string]$ImageRef) {
    az acr repository update --name $RegistryName --image $ImageRef `
        --write-enabled false --delete-enabled false --only-show-errors --output none
    $attributes = az acr repository show --name $RegistryName --image $ImageRef `
        --only-show-errors --output json | ConvertFrom-Json
    if ($attributes.changeableAttributes.writeEnabled -ne $false -or
        $attributes.changeableAttributes.deleteEnabled -ne $false) {
        throw "Could not verify the registry lock on $ImageRef."
    }
    $attributes
}

Push-Location $root
try {
    if (git status --porcelain --untracked-files=all) { throw 'Publication requires a clean checkout.' }
    $revision = git rev-parse --verify HEAD
    if ($revision -cnotmatch '^[0-9a-f]{40}$') { throw 'Expected a full Git commit SHA.' }
    $tags = @($revision)
    if ($ReleaseTag) { $tags += $ReleaseTag }

    if ($requiresStagingRegistry) {
        # An explicit ARM URL can be read with the tenant-only session, independent of CLI subscription discovery.
        $registryId = "/subscriptions/$SubscriptionId/resourceGroups/$ResourceGroup/providers/Microsoft.ContainerRegistry/registries/$RegistryName"
        try {
            $registry = az rest --method get --uri "https://management.azure.com${registryId}?api-version=2025-11-01" `
                --query '{id:id,loginServer:properties.loginServer,adminUserEnabled:properties.adminUserEnabled}' `
                --only-show-errors --output json | ConvertFrom-Json
        } catch {
            throw "Could not read the staging ACR metadata at $registryId. Verify Microsoft.ContainerRegistry/registries/read at that resource scope before proceeding."
        }
    } else {
        $registry = az acr show --name $RegistryName --resource-group $ResourceGroup `
            --query '{id:id,loginServer:loginServer,adminUserEnabled:adminUserEnabled}' --only-show-errors --output json | ConvertFrom-Json
    }
    if (!$registry.id -or $registry.loginServer -cnotmatch '^[a-z0-9.-]+$') { throw 'Could not resolve the target registry.' }
    if ($requiresStagingRegistry -and ($registry.loginServer -cne 'rfdemockmuhabte5aqa.azurecr.io' -or
        $registry.id -ne $registryId -or
        $registry.adminUserEnabled -isnot [bool] -or $registry.adminUserEnabled)) {
        throw 'Manual publication requires the approved staging ACR with admin authentication disabled.'
    }
    if ($requiresStagingRegistry) {
        # Existing ACR CLI commands need a real subscription context, especially ARM-side import.
        try {
            $available = @(az account list --refresh --query "[?id=='$SubscriptionId' && state=='Enabled'].id" `
                --only-show-errors --output tsv)
        } catch {
            throw 'Tenant login and staging ACR metadata access succeeded, but Azure CLI could not refresh its subscription context. Hold publication and review CLI subscription discovery.'
        }
        if ($available.Count -ne 1 -or $available[0] -ne $SubscriptionId.ToString()) {
            throw 'Tenant login and staging ACR metadata access succeeded, but Azure CLI did not discover the expected enabled subscription. Hold publication and review CLI subscription discovery.'
        }
        az account set --subscription $SubscriptionId --only-show-errors --output none
    }
    $repositories = @(az acr repository list --name $RegistryName --only-show-errors --output json | ConvertFrom-Json)
    $components = @('api','worker')
    if ($StagingRelease) { $components += 'migration','staging-smoke' }
    if ($DatabaseInit) { $components = @('db-init') }
    $candidates = foreach ($name in $components) {
        $repository = "retailflow-$name"
        $image = "${repository}:candidate"
        $metadata = docker image inspect --format '{{json .}}' $image | ConvertFrom-Json
        $scan = Get-Content -LiteralPath (Join-Path $reports "$name.json") -Raw | ConvertFrom-Json
        if ($metadata.Id -cnotmatch '^sha256:[0-9a-f]{64}$' -or $metadata.Os -cne 'linux' -or $metadata.Architecture -cne 'amd64' -or
            $metadata.Config.Labels.'org.opencontainers.image.revision' -cne $revision -or
            $scan.imageId -cne $metadata.Id -or $scan.reference -cne $image -or
            $scan.kind -cne 'runtime' -or $scan.name -cne $name -or $scan.blocked -isnot [bool] -or $scan.blocked -or
            $scan.highCritical -ne 0 -or $scan.secretMatches -ne 0) {
            throw "$image is not an audited Linux amd64 image for Git commit $revision."
        }
        if ($repository -in $repositories) {
            $existing = @(az acr repository show-tags --name $RegistryName --repository $repository `
                --only-show-errors --output json | ConvertFrom-Json)
            foreach ($tag in $tags) {
                if ($tag -cin $existing) { throw "Publication refused because ${repository}:$tag already exists." }
            }
        }
        $candidate = [pscustomobject]@{ repository = $repository; imageId = $metadata.Id; digest = $null }
        if ($DatabaseInit) {
            $scanTime = [DateTimeOffset]::MinValue
            if ($metadata.Config.User -cne '70:70' -or $scan.total -isnot [long] -or $scan.total -lt 0 -or
                ![DateTimeOffset]::TryParse([string]$scan.scannedUtc, [ref]$scanTime)) {
                throw 'Missing initializer scan evidence or incorrect runtime user.'
            }
            $candidate | Add-Member -NotePropertyName scanEvidence -NotePropertyValue ([ordered]@{
                imageId = $metadata.Id; scannedUtc = $scanTime.UtcDateTime.ToString('o')
                total = $scan.total; highCritical = 0; secretMatches = 0
            })
        }
        $candidate
    }

    if ($requiresStagingRegistry) {
        # Use the existing Azure CLI OIDC session. Never request an exposed token or an admin credential.
        az acr login --name $RegistryName --resource-group $ResourceGroup --only-show-errors --output none
    }

    # Upload audited image IDs under unique staging tags before reserving any release names.
    $stagingTag = "stage-$($revision.Substring(0,12))-$([Guid]::NewGuid().ToString('N'))"
    foreach ($candidate in $candidates) {
        $repository = $candidate.repository
        $staged = "$($registry.loginServer)/${repository}:$stagingTag"
        docker tag $candidate.imageId $staged
        $pushOutput = docker push $staged
        $pushOutput | Out-Host
        $pushedDigests = [regex]::Matches(($pushOutput -join "`n"), '(?m)\bdigest: (sha256:[0-9a-f]{64})\s+size:')
        $published = az acr repository show --name $RegistryName --image "${repository}:$stagingTag" `
            --only-show-errors --output json | ConvertFrom-Json
        if ($pushedDigests.Count -ne 1 -or $published.digest -cne $pushedDigests[0].Groups[1].Value) {
            throw "The pushed digest and registry digest differ for $repository."
        }
        $candidate.digest = $published.digest
        Write-Host "Staged $staged at $($candidate.digest)."
    }

    $images = foreach ($candidate in $candidates) {
        $repository = $candidate.repository
        $digest = $candidate.digest
        foreach ($tag in $tags) {
            $tagRef = "${repository}:$tag"
            # ACR import's default NoForce mode refuses an existing destination tag.
            az acr import --name $RegistryName --resource-group $ResourceGroup --registry $registry.id `
                --source "$repository@$digest" --image $tagRef --only-show-errors --output none
            $tagMetadata = Set-RegistryLock -ImageRef $tagRef
            if ($tagMetadata.digest -cne $digest) { throw "Digest verification failed for $tagRef." }
        }
        $manifest = Set-RegistryLock -ImageRef "$repository@$digest"
        if ($manifest.digest -cne $digest) { throw "Digest lock verification failed for $repository." }
        $publishedImage = [ordered]@{
            repository = $repository
            tags = $tags
            digest = $digest
            reference = "$($registry.loginServer)/$repository@$digest"
            stagingTag = $stagingTag
        }
        if ($DatabaseInit) { $publishedImage.scanEvidence = $candidate.scanEvidence }
        $publishedImage
    }

    [ordered]@{ revision = $revision; registry = $registry.loginServer; images = @($images) } | ConvertTo-Json -Depth 5
} finally {
    Pop-Location
}
