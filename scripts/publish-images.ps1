#requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9]{5,50}$')][string]$RegistryName,
    [Parameter(Mandatory)][string]$ResourceGroup,
    [Parameter(Mandatory)][string]$ScanReportDirectory,
    [guid]$SubscriptionId,
    [guid]$TenantId,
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
if ($requiresStagingRegistry -and (!$TenantId -or $TenantId -eq [guid]::Empty)) {
    throw 'Manual publication requires the approved staging ACR tenant ID.'
}
. "$PSScriptRoot/acr-tenant-publication.ps1"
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

$registry = $null
$metadataTokens = @{}
$dockerDirectory = $null
$oldDockerConfig = $env:DOCKER_CONFIG
Push-Location $root
try {
    if (git status --porcelain --untracked-files=all) { throw 'Publication requires a clean checkout.' }
    $revision = git rev-parse --verify HEAD
    if ($revision -cnotmatch '^[0-9a-f]{40}$') { throw 'Expected a full Git commit SHA.' }
    $tags = @($revision)
    if ($ReleaseTag) { $tags += $ReleaseTag }

    if (!$requiresStagingRegistry) {
        $registry = az acr show --name $RegistryName --resource-group $ResourceGroup `
            --query '{id:id,loginServer:loginServer,adminUserEnabled:adminUserEnabled}' --only-show-errors --output json | ConvertFrom-Json
        if (!$registry.id -or $registry.loginServer -cnotmatch '^[a-z0-9.-]+$') { throw 'Could not resolve the target registry.' }
        $repositories = @(az acr repository list --name $RegistryName --only-show-errors --output json | ConvertFrom-Json)
    }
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
        if (!$requiresStagingRegistry -and $repository -in $repositories) {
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
        $registry = New-TenantRegistry $SubscriptionId $TenantId $ResourceGroup $RegistryName
        foreach ($candidate in $candidates) {
            $repository = $candidate.repository
            $metadataTokens[$repository] = Get-AcrMetadataToken $registry $repository
            foreach ($tag in $tags) {
                if (Read-AcrMetadata $registry $repository $tag $metadataTokens[$repository] -AllowMissing) {
                    throw "Publication refused because ${repository}:$tag already exists."
                }
            }
        }
        $dockerDirectory = [IO.Directory]::CreateTempSubdirectory('retailflow-acr-')
        # A populated auths map prevents Docker from auto-selecting a shared credential helper.
        Set-Content -LiteralPath (Join-Path $dockerDirectory.FullName 'config.json') -Value '{"auths":{"unused.invalid":{}}}'
        $env:DOCKER_CONFIG = $dockerDirectory.FullName
        Connect-TenantRegistryDocker $registry
    }

    # Upload audited image IDs under unique staging tags before reserving any release names.
    $stagingTag = "stage-$($revision.Substring(0,12))-$([Guid]::NewGuid().ToString('N'))"
    foreach ($candidate in $candidates) {
        $repository = $candidate.repository
        $staged = "$($registry.loginServer)/${repository}:$stagingTag"
        docker tag $candidate.imageId $staged
        if ($requiresStagingRegistry) {
            try { $pushOutput = docker push $staged 2>$null }
            catch { throw "Docker could not upload the staging tag for $repository." }
        } else {
            $pushOutput = docker push $staged
            $pushOutput | Out-Host
        }
        $pushedDigests = [regex]::Matches(($pushOutput -join "`n"), '(?m)\bdigest: (sha256:[0-9a-f]{64})\s+size:')
        $published = if ($requiresStagingRegistry) {
            Read-AcrMetadata $registry $repository $stagingTag $metadataTokens[$repository]
        } else {
            az acr repository show --name $RegistryName --image "${repository}:$stagingTag" `
                --only-show-errors --output json | ConvertFrom-Json
        }
        if ($pushedDigests.Count -ne 1 -or $published.digest -cne $pushedDigests[0].Groups[1].Value) {
            throw "The pushed digest and registry digest differ for $repository."
        }
        $candidate.digest = $published.digest
        Write-Host "Staged $staged at $($candidate.digest)."
    }

    $images = foreach ($candidate in $candidates) {
        $repository = $candidate.repository
        $digest = $candidate.digest
        $promotionVerification = [ordered]@{}
        foreach ($tag in $tags) {
            $tagRef = "${repository}:$tag"
            if ($requiresStagingRegistry) {
                $promotionVerification[$tag] = Import-AcrImageNoForce $registry $repository $digest $tag $metadataTokens[$repository]
                Set-AcrMetadataLock $registry $repository $tag $digest $metadataTokens[$repository]
            } else {
                # ACR import's default NoForce mode refuses an existing destination tag.
                az acr import --name $RegistryName --resource-group $ResourceGroup --registry $registry.id `
                    --source "$repository@$digest" --image $tagRef --only-show-errors --output none
                $tagMetadata = Set-RegistryLock -ImageRef $tagRef
                if ($tagMetadata.digest -cne $digest) { throw "Digest verification failed for $tagRef." }
            }
        }
        if ($requiresStagingRegistry) {
            Set-AcrMetadataLock $registry $repository $digest $digest $metadataTokens[$repository] -Manifest
        } else {
            $manifest = Set-RegistryLock -ImageRef "$repository@$digest"
            if ($manifest.digest -cne $digest) { throw "Digest lock verification failed for $repository." }
        }
        $publishedImage = [ordered]@{
            repository = $repository
            tags = $tags
            digest = $digest
            reference = "$($registry.loginServer)/$repository@$digest"
            stagingTag = $stagingTag
        }
        if ($requiresStagingRegistry) {
            $publishedImage.promotionVerification = $promotionVerification
            $publishedImage.locksVerified = $true
        }
        if ($DatabaseInit) { $publishedImage.scanEvidence = $candidate.scanEvidence }
        $publishedImage
    }

    [ordered]@{ revision = $revision; registry = $registry.loginServer; images = @($images) } | ConvertTo-Json -Depth 5
} finally {
    Pop-Location
    foreach ($token in $metadataTokens.Values) { $token.Dispose() }
    if ($requiresStagingRegistry -and $registry) {
        $registry.armToken.Dispose()
        $registry.refreshToken.Dispose()
    }
    if ($dockerDirectory) {
        $env:DOCKER_CONFIG = $oldDockerConfig
        [IO.File]::Delete((Join-Path $dockerDirectory.FullName 'config.json'))
        $dockerDirectory.Delete()
    }
}
