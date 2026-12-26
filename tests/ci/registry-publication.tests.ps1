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
}
$digests = @{
    'retailflow-api' = 'sha256:' + ('d' * 64)
    'retailflow-worker' = 'sha256:' + ('e' * 64)
    'retailflow-migration' = 'sha256:' + ('3' * 64)
    'retailflow-staging-smoke' = 'sha256:' + ('4' * 64)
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
        @{ Id = $imageIds[$repo]; Os = 'linux'; Architecture = 'amd64'; Config = @{ Labels = @{ 'org.opencontainers.image.revision' = $revision } } } | ConvertTo-Json -Compress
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
    if ($args[1] -eq 'show') { @{ id = $registryId; loginServer = $registry } | ConvertTo-Json -Compress; return }
    if ($args[1] -eq 'import') {
        $fixture.calls.Add(($args -join ' '))
        $source = $values['--source']
        if ($args -contains '--force' -or $values['--registry'] -ne $registryId -or !$fixture.manifests.ContainsKey($source)) {
            throw 'Import must use NoForce and the staged digest in the selected registry.'
        }
        if ($fixture.race -and $imageRef -eq 'retailflow-api:v1.2.3') {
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
    foreach ($name in $imageIds.Keys) {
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
    'Registry checks passed for default and staging releases, concurrent claims, scan identity and staged digest mismatches.'
} finally {
    foreach ($name in 'api','worker','migration','staging-smoke') {
        Remove-Item -LiteralPath (Join-Path $reportDirectory.FullName "$name.json") -ErrorAction SilentlyContinue
    }
    Remove-Item -LiteralPath $reportDirectory.FullName
}
