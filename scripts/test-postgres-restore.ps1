#Requires -Version 7.3
[CmdletBinding()]
param(
    [string] $Archive,
    [ValidatePattern('^[0-9a-fA-F]{64}$')]
    [string] $ExpectedSha256,
    [ValidateSet('18', '19')]
    [string] $PostgresMajor = '19'
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = Split-Path -Parent $PSScriptRoot
$image = @{
    '18' = 'postgres@sha256:8b91ad9fee480dd9c050dd82285299bd6922db2a7cf19afb00fdb936ec561ce5'
    '19' = 'postgres@sha256:6b82e2d3451fb17269ec8993e3aaad8e02f8d729c8c207a0a3cb83a3e938b6b8'
}[$PostgresMajor]
$runName = 'retailflow-restore-' + [Guid]::NewGuid().ToString('N')
$sourceContainer = "$runName-source"
$restoreContainer = "$runName-target"
$startedContainers = [System.Collections.Generic.List[string]]::new()
$backupPath = '/tmp/retailflow-backup.dump'
$restoreDatabase = 'retailflow_restore_test'

if ([bool]$Archive -ne [bool]$ExpectedSha256) {
    throw 'Provide both -Archive and the SHA-256 from its protected backup record, or omit both for the seeded test.'
}
if ($Archive) {
    $archiveFile = Get-Item -LiteralPath $Archive
    if ($archiveFile -isnot [System.IO.FileInfo]) { throw 'The archive must be a file.' }
    if ((Get-FileHash -LiteralPath $archiveFile.FullName -Algorithm SHA256).Hash -ne $ExpectedSha256) {
        throw 'The archive does not match its recorded SHA-256.'
    }
}

function Invoke-Docker {
    & docker @args
    if ($LASTEXITCODE -ne 0) { throw "Docker $($args[0]) failed (exit $LASTEXITCODE)." }
}

function Invoke-PracticeSql {
    param([string] $Container, [string] $Database)
    Invoke-Docker exec $Container psql -X -qAt -U postgres -d $Database -v ON_ERROR_STOP=1 -f /tmp/restore-check.sql
}

function Start-PracticeDatabase([string] $Container) {
    # No published ports, bind mounts, or connections to an existing PostgreSQL server.
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $previousPassword = $env:POSTGRES_PASSWORD
    try {
        $env:POSTGRES_PASSWORD = [Guid]::NewGuid().ToString('N')
        Invoke-Docker run --pull=never --detach --rm --network none --name $Container --env POSTGRES_PASSWORD $image | Out-Null
        $startedContainers.Add($Container)
    } finally {
        $env:POSTGRES_PASSWORD = $previousPassword
    }

    $deadline = [DateTime]::UtcNow.AddSeconds(45)
    do {
        docker exec $Container pg_isready -q -h 127.0.0.1 -U postgres -d postgres
        $ready = $LASTEXITCODE -eq 0
        if (!$ready) { Start-Sleep -Milliseconds 500 }
    } until ($ready -or [DateTime]::UtcNow -ge $deadline)
    if (!$ready) { throw "Disposable PostgreSQL $Container did not become ready." }
    Invoke-Docker cp (Join-Path $PSScriptRoot 'postgres-restore-check.sql') "${Container}:/tmp/restore-check.sql" | Out-Null
    [Math]::Round($clock.Elapsed.TotalSeconds, 3)
}

$startedUtc = [DateTime]::UtcNow
$elapsed = [Diagnostics.Stopwatch]::StartNew()
$migrationFile = $null
$fixtureArchive = $null
Push-Location $root
try {
    $sourceEvidence = $null
    $sourceStartupSeconds = $null
    $backupSeconds = $null
    if ($Archive) {
        $recordedHash = $ExpectedSha256
    } else {
        $sourceStartupSeconds = Start-PracticeDatabase $sourceContainer
        $migrationFile = New-TemporaryFile
        $previousConnection = $env:Database__ConnectionString
        try {
            # EF only generates migration SQL. The placeholder cannot connect to the isolated container.
            $env:Database__ConnectionString = 'Host=127.0.0.1;Port=1;Database=offline_restore_test;Username=offline'
            dotnet ef migrations script 0 --idempotent --configuration Release --context RetailFlowDbContext --project src/RetailFlow.Infrastructure --startup-project src/RetailFlow.Api --output $migrationFile.FullName -- --environment Development | Out-Host
            if ($LASTEXITCODE -ne 0) { throw 'Could not generate the migration SQL.' }
        } finally {
            $env:Database__ConnectionString = $previousConnection
        }
        Invoke-Docker cp $migrationFile.FullName "${sourceContainer}:/tmp/migrations.sql" | Out-Null
        Invoke-Docker cp (Join-Path $PSScriptRoot 'seed-dev-data.sql') "${sourceContainer}:/tmp/seed.sql" | Out-Null
        Invoke-Docker exec $sourceContainer createdb -U postgres --template template0 retailflow_demo
        Invoke-Docker exec $sourceContainer psql -X -q -U postgres -d postgres -v ON_ERROR_STOP=1 -c "COMMENT ON DATABASE retailflow_demo IS 'RetailFlow disposable development demo v1'"
        Invoke-Docker exec $sourceContainer psql -X -q -U postgres -d retailflow_demo -v ON_ERROR_STOP=1 -f /tmp/migrations.sql -f /tmp/seed.sql | Out-Null
        $sourceEvidence = Invoke-PracticeSql -Container $sourceContainer -Database 'retailflow_demo'
        $backupClock = [Diagnostics.Stopwatch]::StartNew()
        Invoke-Docker exec $sourceContainer pg_dump -U postgres --format custom --file $backupPath retailflow_demo
        $backupSeconds = [Math]::Round($backupClock.Elapsed.TotalSeconds, 3)
        $recordedHash = ((Invoke-Docker exec $sourceContainer sha256sum $backupPath) -split '\s+')[0]
        $fixtureArchive = New-TemporaryFile
        Invoke-Docker cp "${sourceContainer}:$backupPath" $fixtureArchive.FullName | Out-Null
        $archiveFile = $fixtureArchive
    }

    $startupSeconds = Start-PracticeDatabase $restoreContainer
    Invoke-Docker cp $archiveFile.FullName "${restoreContainer}:$backupPath" | Out-Null
    $archiveHash = ((Invoke-Docker exec $restoreContainer sha256sum $backupPath) -split '\s+')[0]
    if ($archiveHash -ne $recordedHash) { throw 'The staged archive checksum differs.' }
    Invoke-Docker exec $restoreContainer pg_restore --list $backupPath | Out-Null
    Invoke-Docker exec $restoreContainer createdb -U postgres --template template0 $restoreDatabase

    $restoreClock = [Diagnostics.Stopwatch]::StartNew()
    Invoke-Docker exec $restoreContainer pg_restore -U postgres --single-transaction --exit-on-error --no-owner --no-privileges --dbname $restoreDatabase $backupPath
    $restoreSeconds = $restoreClock.Elapsed.TotalSeconds

    $verificationClock = [Diagnostics.Stopwatch]::StartNew()
    $restoredEvidence = Invoke-PracticeSql -Container $restoreContainer -Database $restoreDatabase
    $results = $restoredEvidence | ConvertFrom-Json
    if ($results.migrations.Count -eq 0 -or $results.inventoryChecks -ne 4) {
        throw 'The restored migration history or validated inventory constraints are incomplete.'
    }
    foreach ($check in 'inventoryViolations', 'reservationMismatches', 'missingReservations', 'movementViolations', 'orderTotalViolations') {
        if ($results.$check -ne 0) { throw "Restored data failed ${check}: $($results.$check)." }
    }
    if ($sourceEvidence -and ($sourceEvidence -cne $restoredEvidence -or $results.inventory -eq 0 -or $results.orders -eq 0)) {
        throw 'The restored data did not match the populated fixture baseline.'
    }
    [ordered]@{
        startedUtc = $startedUtc.ToString('o')
        backupKind = if ($Archive) { 'supplied archive' } else { 'fresh fictional demo backup' }
        archiveSha256 = $archiveHash
        pinnedImage = $image
        sourceStartupSeconds = $sourceStartupSeconds
        startupSeconds = $startupSeconds
        backupSeconds = $backupSeconds
        restoreSeconds = [Math]::Round($restoreSeconds, 3)
        verificationSeconds = [Math]::Round($verificationClock.Elapsed.TotalSeconds, 3)
        secondsBeforeCleanup = [Math]::Round($elapsed.Elapsed.TotalSeconds, 3)
        comparedWithSource = [bool]$sourceEvidence
        checks = $results
    } | ConvertTo-Json -Depth 6
} finally {
    try {
        if ($startedContainers.Count) { Invoke-Docker stop @startedContainers | Out-Null }
    } finally {
        if ($migrationFile) { Remove-Item -LiteralPath $migrationFile.FullName }
        if ($fixtureArchive) { Remove-Item -LiteralPath $fixtureArchive.FullName }
        Pop-Location
    }
}
