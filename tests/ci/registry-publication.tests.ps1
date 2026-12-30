#requires -Version 7.3
# Exercise the actual publisher with in-memory Docker, Git and ACR responses.
$ErrorActionPreference = 'Stop'
$revision = 'a' * 40
$registry = 'rfregistry.azurecr.io'
$registryId = '/subscriptions/example/resourceGroups/registry-test/providers/Microsoft.ContainerRegistry/registries/rfregistry'
$imageIds = @{
    'retailflow-api' = 'sha256:' + ('b' * 64)
    'retailflow-worker' = 'sha256:' + ('c' * 64)
    'retailflow-migration' = 'sha256:' + ('1' * 64)
    'retailflow-staging-smoke' = 'sha256:' + ('2' * 64)
    'retailflow-db-init' = 'sha256:' + ('5' * 64)
}
$digests = @{
    'retailflow-api' = 'sha256:' + ('d' * 64)
    'retailflow-worker' = 'sha256:' + ('e' * 64)
    'retailflow-migration' = 'sha256:' + ('3' * 64)
    'retailflow-staging-smoke' = 'sha256:' + ('4' * 64)
    'retailflow-db-init' = 'sha256:' + ('6' * 64)
}
$reportDirectory = New-Item -ItemType Directory (Join-Path ([IO.Path]::GetTempPath()) "registry-test-$([Guid]::NewGuid())")

function New-Fixture {
    @{ tags = @{}; manifests = @{}; calls = [Collections.Generic.List[string]]::new(); race = $false; dirty = $false; digestMismatch = $false }
}

function git {
    switch ($args[0]) {
        'status' { if ($fixture.dirty) { ' M Dockerfile' } }
        'rev-parse' { $revision }
        default { throw 'Unexpected Git command.' }
    }
}

function docker {
    if ($args[0] -eq 'image' -and $args[1] -eq 'inspect') {
        $repo = ($args[-1] -split ':')[0]
        @{ Id = $imageIds[$repo]; Os = 'linux'; Architecture = 'amd64'; Config = @{
            User = if ($fixture.rootUser) { '0:0' } else { '70:70' }
            Labels = @{ 'org.opencontainers.image.revision' = $revision }
        } } | ConvertTo-Json -Compress
        return
    }
    $fixture.calls.Add(($args -join ' '))
    $tagRef = ($args[-1] -split '/', 2)[1]
    $repo = ($tagRef -split ':')[0]
    if ($tagRef -notmatch ':stage-[a-f0-9-]+$') { throw 'Only staging refs may be pushed using Docker.' }
    if ($args[0] -eq 'tag' -and $args[1] -eq $imageIds[$repo]) { return }
    if ($args[0] -eq 'push') {
        $remoteDigest = if ($fixture.digestMismatch) { 'sha256:' + ('f' * 64) } else { $digests[$repo] }
        $fixture.tags[$tagRef] = @{ digest = $remoteDigest; changeableAttributes = @{ writeEnabled = $true; deleteEnabled = $true } }
        $fixture.manifests["$repo@$($digests[$repo])"] = @{ digest = $digests[$repo]; changeableAttributes = @{ writeEnabled = $true; deleteEnabled = $true } }
        "digest: $($digests[$repo]) size: 123"
        return
    }
    throw 'Unexpected Docker mutation.'
}

function az {
    $values = @{}
    for ($index = 0; $index -lt $args.Count - 1; $index++) {
        if ($args[$index] -like '--*') { $values[$args[$index]] = $args[$index + 1] }
    }
    $imageRef = $values['--image']
    if ($args[0] -eq 'rest') {
        if ($values['--method'] -cne 'get' -or
            $values['--uri'] -cne "https://management.azure.com${registryId}?api-version=2025-11-01" -or $values['--subscription']) {
            throw 'Expected a tenant-context ARM GET on the exact staging registry.'
        }
        if ($fixture.deniedMetadata) { throw 'Simulated ARM 403.' }
        $fixture.metadataRead = $true
        @{ id = $registryId; loginServer = $registry; adminUserEnabled = [bool]$fixture.adminEnabled } | ConvertTo-Json -Compress
        return
    }
    if ($args[0] -eq 'account') {
        if (!$fixture.metadataRead) { throw 'Subscription discovery ran before the registry read.' }
        if ($args[1] -eq 'list' -and '--refresh' -cin $args) {
            if ($fixture.failedRefresh) { throw 'Simulated subscription discovery error.' }
            if (!$fixture.noSubscription) { $options.SubscriptionId.ToString() }
            return
        }
        if ($args[1] -eq 'set' -and $values['--subscription'] -eq $options.SubscriptionId -and !$fixture.noSubscription) {
            $fixture.subscriptionSet = $true
            return
        }
        throw 'Unexpected subscription selection.'
    }
    if ($args[1] -eq 'show') {
        @{ id = $registryId; loginServer = $registry; adminUserEnabled = [bool]$fixture.adminEnabled } | ConvertTo-Json -Compress
        return
    }
    if ($args[1] -eq 'login') {
        if (!$fixture.subscriptionSet -or ($args -join ' ') -cne
            'acr login --name rfdemockmuhabte5aqa --resource-group rg-retailflow-staging --only-show-errors --output none') {
            throw 'Expected Azure CLI session authentication without exposed token or credentials.'
        }
        $fixture.calls.Add('acr login')
        return
    }
    if ($args[1] -eq 'import') {
        $fixture.calls.Add(($args -join ' '))
        $source = $values['--source']
        if ($args -contains '--force' -or $values['--registry'] -ne $registryId -or !$fixture.manifests.ContainsKey($source)) {
            throw 'Import must use NoForce and the staged digest in the selected registry.'
        }
        if ($fixture.race -and $imageRef -in 'retailflow-api:v1.2.3',"retailflow-db-init:$revision") {
            $fixture.tags[$imageRef] = @{ digest = 'sha256:' + ('f' * 64) }
        }
        if ($fixture.tags.ContainsKey($imageRef)) { throw 'Registry rejected existing tag in NoForce mode.' }
        $fixture.tags[$imageRef] = @{ digest = ($source -split '@')[1]; changeableAttributes = @{ writeEnabled = $true; deleteEnabled = $true } }
        return
    }
    switch ($args[2]) {
        'list' {
            ConvertTo-Json -InputObject @($fixture.tags.Keys | ForEach-Object { ($_ -split ':')[0] } | Sort-Object -Unique) -Compress
        }
        'show-tags' {
            $repo = $values['--repository']
            ConvertTo-Json -InputObject @($fixture.tags.Keys | Where-Object { $_ -like "${repo}:*" } | ForEach-Object { ($_ -split ':')[1] }) -Compress
        }
        'show' {
            $entry = if ($imageRef -like '*@*') { $fixture.manifests[$imageRef] } else { $fixture.tags[$imageRef] }
            if (!$entry) { throw 'Missing registry metadata.' }
            $entry | ConvertTo-Json -Compress
        }
        'update' {
            $fixture.calls.Add(($args -join ' '))
            if ($values['--write-enabled'] -ne 'false' -or $values['--delete-enabled'] -ne 'false') { throw 'Expected a write and delete lock.' }
            $entry = if ($imageRef -like '*@*') { $fixture.manifests[$imageRef] } else { $fixture.tags[$imageRef] }
            $entry.changeableAttributes = @{ writeEnabled = $false; deleteEnabled = $false }
        }
        default { throw 'Unexpected ACR command.' }
    }
}

function Assert-Refused([string]$Expected) {
    try { & $publisher @options | Out-Null; throw 'Publication unexpectedly succeeded.' }
    catch { if ($_.Exception.Message -notlike "*$Expected*") { throw } }
}

$publisher = Join-Path $PSScriptRoot '../../scripts/publish-images.ps1'
$options = @{ RegistryName = 'rfregistry'; ResourceGroup = 'registry-test'; ScanReportDirectory = $reportDirectory.FullName; ReleaseTag = 'v1.2.3' }
try {
    foreach ($name in 'api','worker','migration','staging-smoke') {
        @{ imageId = $imageIds["retailflow-$name"]; reference = "retailflow-${name}:candidate"; blocked = $false
           name = $name; kind = 'runtime'; highCritical = 0; secretMatches = 0 } |
            ConvertTo-Json | Set-Content -LiteralPath (Join-Path $reportDirectory.FullName "$name.json")
    }

    $fixture = New-Fixture
    $receipt = & $publisher @options | ConvertFrom-Json
    foreach ($name in 'retailflow-api','retailflow-worker') {
        foreach ($tag in $revision,'v1.2.3') {
            $entry = $fixture.tags["${name}:$tag"]
            if ($entry.digest -ne $digests[$name] -or $entry.changeableAttributes.writeEnabled -ne $false -or
                $entry.changeableAttributes.deleteEnabled -ne $false) { throw 'Published tag was not verified and locked.' }
        }
        if ($fixture.manifests["$name@$($digests[$name])"].changeableAttributes.deleteEnabled -ne $false) { throw 'Published digest was not locked.' }
    }
    if ($receipt.revision -ne $revision -or $receipt.images.Count -ne 2) { throw 'Unexpected publication receipt.' }

    $fixture.calls.Clear()
    Assert-Refused 'already exists'
    if ($fixture.calls.Count) { throw 'An existing commit tag allowed a mutation.' }

    $fixture = New-Fixture
    $fixture.tags['retailflow-worker:v1.2.3'] = @{ digest = $digests['retailflow-worker'] }
    Assert-Refused 'already exists'
    if ($fixture.calls.Count) { throw 'An existing release alias allowed a mutation.' }

    $fixture = New-Fixture
    $fixture.race = $true
    Assert-Refused 'NoForce'
    if ($fixture.tags['retailflow-api:v1.2.3'].digest -ne ('sha256:' + ('f' * 64))) { throw 'Concurrent claim was overwritten.' }

    $fixture = New-Fixture
    $fixture.dirty = $true
    Assert-Refused 'clean checkout'
    if ($fixture.calls.Count) { throw 'A dirty checkout allowed a mutation.' }

    $fixture = New-Fixture
    $fixture.digestMismatch = $true
    Assert-Refused 'digest and registry digest differ'
    if ($fixture.calls -match '^acr import ') { throw 'A staged digest mismatch allowed promotion.' }

    $fixture = New-Fixture
    $options.ReleaseTag = ''
    $receipt = & $publisher @options | ConvertFrom-Json
    if ($receipt.images.Count -ne 2 -or @($receipt.images | Where-Object { $_.tags.Count -ne 1 -or $_.tags[0] -ne $revision }).Count) {
        throw 'SHA-only publication unexpectedly created a release alias.'
    }

    $fixture = New-Fixture
    $scanPath = Join-Path $reportDirectory.FullName 'worker.json'
    $scan = Get-Content -LiteralPath $scanPath -Raw | ConvertFrom-Json
    $scan.imageId = $imageIds['retailflow-api']
    $scan | ConvertTo-Json | Set-Content -LiteralPath $scanPath
    Assert-Refused 'not an audited'
    if ($fixture.calls.Count) { throw 'A mismatched scan allowed a mutation.' }

    $scan.imageId = $imageIds['retailflow-worker']
    foreach ($unsafe in $null, 1) {
        $scan.secretMatches = $unsafe
        $scan | ConvertTo-Json | Set-Content -LiteralPath $scanPath
        Assert-Refused 'not an audited'
        if ($fixture.calls.Count) { throw 'Missing or unsafe secret scan allowed a mutation.' }
    }
    $scan.secretMatches = 0
    $scan | ConvertTo-Json | Set-Content -LiteralPath $scanPath
    $fixture = New-Fixture
    $options.StagingRelease = $true
    $receipt = & $publisher @options | ConvertFrom-Json
    if ($receipt.images.Count -ne 4) { throw 'Staging publication did not publish all four release images.' }
    foreach ($name in $imageIds.Keys | Where-Object { $_ -ne 'retailflow-db-init' }) {
        $entry = $fixture.tags["${name}:$revision"]
        if ($entry.digest -ne $digests[$name] -or $entry.changeableAttributes.writeEnabled -ne $false) {
            throw "Missing locked staging commit tag for $name."
        }
    }
    $fixture = New-Fixture
    $scanPath = Join-Path $reportDirectory.FullName 'staging-smoke.json'
    $scan = Get-Content -LiteralPath $scanPath -Raw | ConvertFrom-Json
    $scan.blocked = $true
    $scan | ConvertTo-Json | Set-Content -LiteralPath $scanPath
    Assert-Refused 'not an audited'
    if ($fixture.calls.Count) { throw 'A blocked smoke image allowed publication.' }
    $options.Remove('StagingRelease')
    $options.DatabaseInit = $true
    $fixture = New-Fixture
    Assert-Refused 'requires the staging registry'
    $options.RegistryName = 'rfdemockmuhabte5aqa'
    $options.ResourceGroup = 'rg-retailflow-staging'
    $registry = 'rfdemockmuhabte5aqa.azurecr.io'
    $registryId = '/subscriptions/aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa/resourceGroups/rg-retailflow-staging/providers/Microsoft.ContainerRegistry/registries/rfdemockmuhabte5aqa'
    $options.Remove('DatabaseInit')
    $options.ManualRegistryPublication = $true
    $fixture = New-Fixture
    Assert-Refused 'requires the approved staging ACR subscription ID'
    $options.SubscriptionId = [guid]'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'
    foreach ($mode in 'ManualRegistryPublication','DatabaseInit') {
        $options.Remove('ManualRegistryPublication')
        $options.Remove('DatabaseInit')
        $options[$mode] = $true
        foreach ($failure in 'deniedMetadata','noSubscription','failedRefresh') {
            $fixture = New-Fixture
            $fixture[$failure] = $true
            $message = if ($failure -eq 'deniedMetadata') { 'Microsoft.ContainerRegistry/registries/read' } else { 'Hold publication' }
            Assert-Refused $message
            if ($fixture.calls.Count -or $fixture.subscriptionSet) { throw 'Failed preflight attempted publication.' }
        }
    }
    $options.Remove('DatabaseInit')
    $options.ManualRegistryPublication = $true
    $fixture = New-Fixture
    $fixture.adminEnabled = $true
    Assert-Refused 'admin authentication disabled'
    if ($fixture.calls.Count) { throw 'An enabled admin account allowed manual backend publication.' }
    $fixture = New-Fixture
    $receipt = & $publisher @options | ConvertFrom-Json
    if (($receipt.images.repository -join ',') -cne 'retailflow-api,retailflow-worker' -or $fixture.calls[0] -cne 'acr login') {
        throw 'Manual backend publication changed the approved repository set or authentication path.'
    }
    $options.Remove('ManualRegistryPublication')
    $options.DatabaseInit = $true
    $path = Join-Path $reportDirectory.FullName 'db-init.json'
    $dbScan = @{
        imageId = $imageIds['retailflow-db-init']; reference = 'retailflow-db-init:candidate'
        blocked = $false; name = 'db-init'; kind = 'runtime'; highCritical = 0
        secretMatches = 0; total = 1; scannedUtc = '2026-12-27T00:00:00Z'
    }
    foreach ($failure in 'missing','blocked','image-id','root','admin') {
        $fixture = New-Fixture
        $report = $dbScan.Clone()
        switch ($failure) {
            'blocked' { $report.secretMatches = 1 }
            'image-id' { $report.imageId = $imageIds['retailflow-api'] }
            'root' { $fixture.rootUser = $true }
            'admin' { $fixture.adminEnabled = $true }
        }
        if ($failure -ne 'missing') { $report | ConvertTo-Json | Set-Content -LiteralPath $path }
        $message = switch ($failure) {
            'missing' { 'db-init.json' }
            'root' { 'incorrect runtime user' }
            'admin' { 'admin authentication disabled' }
            default { 'not an audited' }
        }
        Assert-Refused $message
        if ($fixture.calls.Count) { throw 'An unsafe initializer was logged in or uploaded.' }
    }
    $dbScan | ConvertTo-Json | Set-Content -LiteralPath $path
    $fixture = New-Fixture
    $receipt = & $publisher @options | ConvertFrom-Json
    $dbImage = $receipt.images[0]
    if ($receipt.revision -cne $revision -or $receipt.images.Count -ne 1 -or
        $dbImage.reference -cne "$registry/retailflow-db-init@$($digests['retailflow-db-init'])" -or
        ($dbImage.tags -join ',') -cne $revision -or $dbImage.scanEvidence.imageId -cne $dbScan.imageId -or
        $dbImage.scanEvidence.total -ne 1 -or $fixture.calls[0] -cne 'acr login' -or
        $fixture.tags["retailflow-db-init:$revision"].changeableAttributes.deleteEnabled -ne $false -or
        $fixture.manifests["retailflow-db-init@$($dbImage.digest)"].changeableAttributes.writeEnabled -ne $false) {
        throw 'Initializer publication receipt, authentication, or locks differed from the approved contract.'
    }
    $fixture.calls.Clear()
    Assert-Refused 'already exists'
    if ($fixture.calls.Count) { throw 'Initializer overwrite was attempted.' }
    $fixture = New-Fixture
    $fixture.race = $true
    Assert-Refused 'NoForce'
    if ($fixture.tags["retailflow-db-init:$revision"].digest -ne ('sha256:' + ('f' * 64))) {
        throw 'A concurrent initializer tag claim was overwritten.'
    }
    'Registry checks passed for default and staging releases, concurrent claims, scan identity and staged digest mismatches.'
    'Initializer checks passed for staging-only scope, sanitized receipt, credential-free login, scan failures and no-overwrite promotion.'
} finally {
    foreach ($name in 'api','worker','migration','staging-smoke','db-init') {
        Remove-Item -LiteralPath (Join-Path $reportDirectory.FullName "$name.json") -ErrorAction SilentlyContinue
    }
    Remove-Item -LiteralPath $reportDirectory.FullName
}
& "$PSScriptRoot/registry-build-artifact.tests.ps1"
