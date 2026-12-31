#requires -Version 7.3
# Exercise the actual publisher with in-memory Docker, Git and ACR responses.
$ErrorActionPreference = 'Stop'
$revision = 'a' * 40
$registryHost = 'rfregistry.azurecr.io'
$registryId = '/subscriptions/example/resourceGroups/registry-test/providers/Microsoft.ContainerRegistry/registries/rfregistry'
$expectedTenant = [guid]'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb'
$publisherClient = [guid]'207c1e28-5214-4a10-850d-9cd97bf0f855'
$publisherPrincipal = [guid]'cccccccc-cccc-cccc-cccc-cccccccccccc'
$armCorrelation = [guid]'dddddddd-dddd-dddd-dddd-dddddddddddd'
$canaries = @{ arm = 'fixture-sensitive-arm'; entra = 'fixture-sensitive-entra'; refresh = 'fixture-sensitive-refresh'; metadata = 'fixture-sensitive-metadata' }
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
    @{ tags = @{}; manifests = @{}; calls = [Collections.Generic.List[string]]::new()
        tokenRequests = [Collections.Generic.List[string]]::new(); race = $false; dirty = $false; digestMismatch = $false }
}

function New-FixtureToken([hashtable]$Claims) {
    $json = $Claims | ConvertTo-Json -Compress
    $payload = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($json)).TrimEnd('=').Replace('+','-').Replace('/','_')
    "fixture.$payload.signature"
}

function git {
    switch ($args[0]) {
        'status' { if ($fixture.dirty) { ' M Dockerfile' } }
        'rev-parse' { $revision }
        default { throw 'Unexpected Git command.' }
    }
}

function docker {
    end {
        if ($args[0] -eq 'login') {
            if (($args -join ' ') -cne "login --username 00000000-0000-0000-0000-000000000000 --password-stdin $registryHost" -or
                (@($input) -join '') -cne $canaries.refresh -or !(Test-Path -LiteralPath (Join-Path $env:DOCKER_CONFIG 'config.json'))) {
                throw 'Expected refresh token via stdin and an isolated Docker configuration.'
            }
            $fixture.calls.Add('docker login stdin')
            $fixture.dockerConfig = $env:DOCKER_CONFIG
            if ($fixture.deniedLogin) { throw $canaries.refresh }
            $canaries.refresh
            return
        }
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
            if ($options.DatabaseInit -or $options.ManualRegistryPublication) { $canaries.refresh }
            return
        }
        throw 'Unexpected Docker mutation.'
    }
}

function az {
    $values = @{}
    for ($index = 0; $index -lt $args.Count - 1; $index++) {
        if ($args[$index] -like '--*') { $values[$args[$index]] = $args[$index + 1] }
    }
    $imageRef = $values['--image']
    if ($options.DatabaseInit -or $options.ManualRegistryPublication) {
        $resource = $values['--resource']
        if ($args[0] -cne 'account' -or $args[1] -cne 'get-access-token' -or $values['--tenant'] -ne $expectedTenant -or
            '--subscription' -cin $args -or $resource -cnotin 'https://management.azure.com/','https://containerregistry.azure.net') {
            throw 'Tenant-only publication may use Azure CLI only to acquire tenant tokens.'
        }
        if ($resource -eq 'https://containerregistry.azure.net' -and !$fixture.metadataRead) { throw 'Registry must be verified first.' }
        $fixture.tokenRequests.Add($resource)
        $arm = $resource -ceq 'https://management.azure.com/'
        $claims = @{
            aud = $resource
            tid = if ($fixture.wrongTokenTenant) { [guid]::Empty } else { $expectedTenant }
            oid = if (!$arm -and $fixture.differentPrincipal) { 'eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee' } else { $publisherPrincipal }
            jti = if ($arm) { $canaries.arm } else { $canaries.entra }
        }
        $clientClaim = if ($arm) { 'appid' } else { 'azp' }
        $claims[$clientClaim] = if ($fixture.wrongClient) { '633232e5-b1c8-4523-8462-e096d036a099' } else { $publisherClient }
        if ($arm -and $fixture.acrAudienceForArm) { $claims.aud = 'https://containerregistry.azure.net' }
        if (!$arm -and $fixture.armAudienceForAcr) { $claims.aud = 'https://management.azure.com/' }
        $returnedTenant = if ($fixture.wrongTenant) { [guid]::Empty } else { $expectedTenant }
        $tokenValue = New-FixtureToken $claims
        if ($arm) { $fixture.armToken = $tokenValue } else { $fixture.entraToken = $tokenValue }
        @{ token = $tokenValue; tenant = $returnedTenant } | ConvertTo-Json -Compress
        return
    }
    if ($args[1] -eq 'show') {
        @{ id = $registryId; loginServer = $registryHost; adminUserEnabled = [bool]$fixture.adminEnabled } | ConvertTo-Json -Compress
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

function New-HttpResponse([int]$Status, $Data, [hashtable]$Headers = @{}) {
    @{ StatusCode = $Status; Content = ($Data | ConvertTo-Json -Depth 6 -Compress); Headers = $Headers }
}

function Invoke-WebRequest {
    param([uri]$Uri, $Method, $MaximumRedirection, [switch]$SkipHttpErrorCheck, $TimeoutSec,
        $ErrorAction, $Verbose, $Debug, $Authentication, [securestring]$Token, $Body, $ContentType)
    if (!$SkipHttpErrorCheck -or $MaximumRedirection -ne 0 -or $Verbose -or $Debug -or $Uri.Scheme -cne 'https') {
        throw 'Unsafe publication HTTP request.'
    }
    $bearer = if ($Token -and $Authentication -ceq 'Bearer') { ConvertFrom-SecureString $Token -AsPlainText }
    $armRegistry = "https://management.azure.com$registryId"
    if ($Method -eq 'GET' -and $Uri.AbsoluteUri -ceq "${armRegistry}?api-version=2025-11-01" -and $bearer -ceq $fixture.armToken) {
        $fixture.armGet = $true
        if ($fixture.deniedMetadata -or $fixture.unknownArmError) {
            $code = if ($fixture.unknownArmError) { $canaries.arm } else { 'AuthorizationFailed' }
            return (New-HttpResponse 403 @{ error = @{ code = $code; message = "Denied Bearer $bearer $($canaries.refresh)" } } @{
                'x-ms-correlation-request-id' = @($armCorrelation.ToString())
                'x-ms-request-id' = @($canaries.metadata)
                Authorization = "Bearer $bearer"
            })
        }
        $fixture.metadataRead = $true
        return (New-HttpResponse 200 @{
            id = if ($fixture.wrongRegistry) { "$registryId-other" } else { $registryId }
            name = if ($fixture.wrongName) { 'wrongregistry' } else { 'rfdemockmuhabte5aqa' }
            properties = @{
                loginServer = if ($fixture.wrongServer) { 'unreviewed.azurecr.io' } else { $registryHost }
                adminUserEnabled = [bool]$fixture.adminEnabled
                roleAssignmentMode = 'LegacyRegistryPermissions'
            }
        })
    }
    if ($Method -eq 'POST' -and $Uri.Host -ceq $registryHost -and $ContentType -ceq 'application/x-www-form-urlencoded' -and !$Token) {
        if ($Uri.PathAndQuery -ceq '/oauth2/exchange' -and $Body.Count -eq 4 -and $Body.grant_type -ceq 'access_token' -and
            $Body.service -ceq $registryHost -and $Body.tenant -ceq $expectedTenant.ToString() -and $Body.access_token -ceq $fixture.entraToken) {
            $fixture.exchange = $true
            if ($fixture.deniedExchange) { return (New-HttpResponse 401 $canaries.entra) }
            return (New-HttpResponse 200 @{ refresh_token = $canaries.refresh })
        }
        if ($Uri.PathAndQuery -ceq '/oauth2/token' -and $Body.Count -eq 4 -and $Body.grant_type -ceq 'refresh_token' -and
            $Body.service -ceq $registryHost -and $Body.refresh_token -ceq $canaries.refresh -and
            $Body.scope -cmatch '^repository:retailflow-(api|worker|db-init):metadata_read,metadata_write$') {
            $fixture.scopedRepository = ($Body.scope -split ':')[1]
            return (New-HttpResponse 200 @{ access_token = "$($canaries.metadata)/$($fixture.scopedRepository)" })
        }
    }
    if ($Method -eq 'POST' -and $Uri.AbsoluteUri -ceq "$armRegistry/importImage?api-version=2025-11-01" -and
        $ContentType -ceq 'application/json' -and $bearer -ceq $fixture.armToken) {
        $import = $Body | ConvertFrom-Json
        $target = $import.targetTags[0]
        $repo = ($target -split ':')[0]
        if ($import.mode -cne 'NoForce' -or $import.source.resourceId -cne $registryId -or $import.targetTags.Count -ne 1 -or
            $import.source.sourceImage -cne "$repo@$($digests[$repo])" -or !$fixture.manifests.ContainsKey($import.source.sourceImage)) {
            throw 'Expected NoForce import from the exact verified registry and digest.'
        }
        $fixture.calls.Add('ARM import NoForce')
        if ($fixture.race) { $fixture.tags[$target] = @{ digest = 'sha256:' + ('f' * 64) } }
        if ($fixture.tags.ContainsKey($target)) { return (New-HttpResponse 409 $canaries.arm) }
        $fixture.tags[$target] = @{
            digest = $digests[$repo]; changeableAttributes = @{ writeEnabled = $true; deleteEnabled = $true }
        }
        if ($fixture.asyncImport) {
            $poll = "https://management.azure.com/subscriptions/$($options.SubscriptionId)/resourceGroups/rg-retailflow-staging/providers/Microsoft.ContainerRegistry/locations/westus3/operationResults/operationStatuses/registries-fixture?api-version=2025-11-01"
            $fixture.poll = $poll
            $fixture.asyncTarget = $target
            if ($fixture.hostilePoll) { $poll = $poll.Replace('management.azure.com','wrong.invalid') }
            return (New-HttpResponse 202 $null @{ Location = @($poll) })
        }
        return (New-HttpResponse 200 $null)
    }
    if ($Method -eq 'GET' -and $Uri.AbsoluteUri -ceq $fixture.poll -and $bearer -ceq $fixture.armToken) {
        $fixture.calls.Add('ARM import poll')
        if ($fixture.deniedPoll) {
            if ($fixture.asyncConflict) { $fixture.tags[$fixture.asyncTarget].digest = 'sha256:' + ('f' * 64) }
            return (New-HttpResponse 403 $canaries.arm)
        }
        if ($fixture.failedImport) { return (New-HttpResponse 200 @{ status = 'Failed'; error = $canaries.arm }) }
        return @{ StatusCode = 200; Content = '' }
    }
    if ($Uri.Host -ceq $registryHost -and
        $Uri.PathAndQuery -cmatch '^/acr/v1/(retailflow-(?:api|worker|db-init))/(_tags|_manifests)/([^/]+)\?api-version=2021-07-01$') {
        $repo = $Matches[1]
        $isManifest = $Matches[2] -ceq '_manifests'
        $ref = [uri]::UnescapeDataString($Matches[3])
        if ($bearer -cne "$($canaries.metadata)/$repo") { throw 'Incorrect repository token scope.' }
        $entry = if ($isManifest) { $fixture.manifests["$repo@$ref"] } else { $fixture.tags["${repo}:$ref"] }
        if (!$entry) { return (New-HttpResponse 404 $null) }
        if ($Method -eq 'PATCH') {
            if ($ContentType -cne 'application/json' -or $Body -cne '{"writeEnabled":false,"deleteEnabled":false}') {
                throw 'Expected both write and delete locks.'
            }
            if ($fixture.deniedLock -or ($isManifest -and $fixture.deniedManifestLock)) {
                return (New-HttpResponse 403 $canaries.metadata)
            }
            if (!$fixture.unlocked) { $entry.changeableAttributes = @{ writeEnabled = $false; deleteEnabled = $false } }
            return (New-HttpResponse 200 $null)
        }
        if ($Method -eq 'GET') {
            $property = if ($isManifest) { 'manifest' } else { 'tag' }
            $record = $entry.Clone()
            if (!$isManifest) { $record.name = $ref }
            return (New-HttpResponse 200 @{ registry = $registryHost; imageName = $repo; $property = $record })
        }
    }
    throw 'Unexpected publication HTTP request.'
}

function Assert-NoCredential([string]$Output) {
    if ($Output -match 'fixture-sensitive-') { throw 'Publication output contained a credential.' }
    foreach ($token in $fixture.armToken, $fixture.entraToken) {
        if ($token -and $Output.Contains($token)) { throw 'Publication output contained an Entra token.' }
    }
}

function Assert-Refused([string]$Expected, [string[]]$RequiredDiagnostics = @()) {
    try {
        & $publisher @options *>&1 | ForEach-Object {
            Assert-NoCredential "$_"
            if ($_ -is [string] -and $_ -match '"revision":') { throw 'Failed publication produced a receipt.' }
        }
        throw 'Publication unexpectedly succeeded.'
    } catch {
        Assert-NoCredential $_.Exception.Message
        if ($_.Exception.Message -notlike "*$Expected*") { throw }
        foreach ($part in $RequiredDiagnostics) {
            if (!$_.Exception.Message.Contains($part)) { throw "Missing expected ARM diagnostic: $part" }
        }
    }
}

function Get-TenantReceipt {
    $output = @(& $publisher @options *>&1)
    Assert-NoCredential ($output -join "`n")
    if (($fixture.tokenRequests -join ',') -cne 'https://management.azure.com/,https://containerregistry.azure.net' -or
        !$fixture.exchange -or $fixture.armToken -ceq $fixture.entraToken) { throw 'Expected separate ARM and ACR tokens and exchanges.' }
    if (Test-Path -LiteralPath $fixture.dockerConfig) { throw 'Docker login credentials were not cleaned up.' }
    ($output | Where-Object { $_ -is [string] } | ConvertFrom-Json)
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
    $registryHost = 'rfdemockmuhabte5aqa.azurecr.io'
    $registryId = '/subscriptions/aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa/resourceGroups/rg-retailflow-staging/providers/Microsoft.ContainerRegistry/registries/rfdemockmuhabte5aqa'
    $options.Remove('DatabaseInit')
    $options.ManualRegistryPublication = $true
    $fixture = New-Fixture
    Assert-Refused 'requires the approved staging ACR subscription ID'
    $options.SubscriptionId = [guid]'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'
    Assert-Refused 'requires the approved staging ACR tenant ID'
    $options.TenantId = $expectedTenant
    $path = Join-Path $reportDirectory.FullName 'db-init.json'
    $dbScan = @{
        imageId = $imageIds['retailflow-db-init']; reference = 'retailflow-db-init:candidate'
        blocked = $false; name = 'db-init'; kind = 'runtime'; highCritical = 0
        secretMatches = 0; total = 1; scannedUtc = '2026-12-27T00:00:00Z'
    }
    $dbScan | ConvertTo-Json | Set-Content -LiteralPath $path
    foreach ($mode in 'ManualRegistryPublication','DatabaseInit') {
        $options.Remove('ManualRegistryPublication')
        $options.Remove('DatabaseInit')
        $options[$mode] = $true
        $failures = [ordered]@{
            deniedMetadata = 'Read exact staging registry metadata failed (HTTP 403)'
            unknownArmError = 'ARM error code: unrecognized'
            wrongName = 'Expected the exact staging registry'
            wrongRegistry = 'Expected the exact staging registry'
            wrongServer = 'Expected the exact staging registry'
            adminEnabled = 'admin authentication disabled'
            wrongTenant = 'expected tenant'
            wrongTokenTenant = 'expected tenant'
            wrongClient = 'does not match the staging publisher'
            acrAudienceForArm = 'Unexpected token audience. Expected https://management.azure.com/'
            armAudienceForAcr = 'Unexpected token audience. Expected https://containerregistry.azure.net'
            differentPrincipal = 'ARM and ACR tokens identify different service principals'
            deniedExchange = 'Exchange Entra token for ACR refresh token failed'
        }
        foreach ($failure in $failures.Keys) {
            $fixture = New-Fixture
            $fixture[$failure] = $true
            if ($failure -eq 'deniedMetadata') {
                Assert-Refused $failures[$failure] -RequiredDiagnostics @(
                    'ARM error code: AuthorizationFailed', "Token tenant: $expectedTenant", "Token client: $publisherClient",
                    "Token principal: $publisherPrincipal", "Scope: $registryId", "x-ms-correlation-request-id: $armCorrelation"
                )
                if ($fixture.tokenRequests.Count -ne 1 -or !$fixture.armGet) { throw 'An ARM denial allowed acquisition of an ACR token.' }
            } else {
                Assert-Refused $failures[$failure]
            }
            if ($failure -in 'wrongTenant','wrongTokenTenant','wrongClient','acrAudienceForArm' -and $fixture.armGet) {
                throw 'An unapproved ARM token was sent.'
            }
            if ($failure -ne 'deniedExchange' -and $fixture.exchange) { throw 'An invalid preflight reached the token exchange.' }
            if ($fixture.calls.Count) { throw 'Failed preflight attempted publication.' }
        }
    }
    $options.Remove('DatabaseInit')
    $options.ManualRegistryPublication = $true
    $fixture = New-Fixture
    $fixture.adminEnabled = $true
    Assert-Refused 'admin authentication disabled'
    if ($fixture.calls.Count) { throw 'An enabled admin account allowed manual backend publication.' }
    $fixture = New-Fixture
    $receipt = Get-TenantReceipt
    if (($receipt.images.repository -join ',') -cne 'retailflow-api,retailflow-worker' -or
        $fixture.calls[0] -cne 'docker login stdin' -or @($receipt.images | Where-Object { $_.locksVerified -ne $true }).Count) {
        throw 'Manual backend publication changed the approved repository set or authentication path.'
    }
    $options.Remove('ManualRegistryPublication')
    $options.DatabaseInit = $true
    Remove-Item -LiteralPath $path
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
    $fixture.asyncImport = $true
    $receipt = Get-TenantReceipt
    $dbImage = $receipt.images[0]
    if ($receipt.revision -cne $revision -or $receipt.images.Count -ne 1 -or
        $dbImage.reference -cne "$registryHost/retailflow-db-init@$($digests['retailflow-db-init'])" -or
        ($dbImage.tags -join ',') -cne $revision -or $dbImage.scanEvidence.imageId -cne $dbScan.imageId -or
        $dbImage.scanEvidence.total -ne 1 -or !$dbImage.locksVerified -or $fixture.calls[0] -cne 'docker login stdin' -or
        'ARM import poll' -cnotin $fixture.calls -or $dbImage.promotionVerification.$revision -cne 'arm-confirmed' -or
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
    $fixture = New-Fixture
    $fixture.asyncImport = $true
    $fixture.deniedPoll = $true
    $receipt = Get-TenantReceipt
    if ($receipt.images[0].promotionVerification.$revision -cne 'registry-observed' -or !$receipt.images[0].locksVerified) {
        throw 'ACR observation was not distinguished from ARM-confirmed promotion in the receipt.'
    }
    $failures = [ordered]@{
        deniedLogin = 'Docker login with the ACR refresh token failed'
        digestMismatch = 'digest and registry digest differ'
        deniedLock = 'ACR metadata lock failed (HTTP 403)'
        deniedManifestLock = 'ACR metadata lock failed (HTTP 403)'
        unlocked = 'write/delete lock verification failed'
        asyncConflict = 'ACR NoForce destination was claimed by a different digest'
        hostilePoll = 'unexpected import operation URL'
        failedImport = 'ACR import did not succeed'
    }
    foreach ($failure in $failures.Keys) {
        $fixture = New-Fixture
        $fixture[$failure] = $true
        $fixture.asyncImport = $failure -in 'asyncConflict','hostilePoll','failedImport'
        $fixture.deniedPoll = $failure -eq 'asyncConflict'
        Assert-Refused $failures[$failure]
        if (Test-Path -LiteralPath $fixture.dockerConfig) { throw 'A failed publication left Docker credentials behind.' }
        if ($failure -eq 'digestMismatch' -and 'ARM import NoForce' -cin $fixture.calls) { throw 'A mismatched digest was promoted.' }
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
