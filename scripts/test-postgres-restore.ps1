#Requires -Version 7.3
[CmdletBinding()]
param(
    [string] $Archive,
    [ValidatePattern('^[0-9a-fA-F]{64}$')]
    [string] $ExpectedSha256
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = Split-Path -Parent $PSScriptRoot
$image = 'postgres@sha256:6b82e2d3451fb17269ec8993e3aaad8e02f8d729c8c207a0a3cb83a3e938b6b8'
$container = 'retailflow-restore-' + [Guid]::NewGuid().ToString('N')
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
    param([string] $Database)
    Invoke-Docker exec $container psql -X -qAt -U postgres -d $Database -v ON_ERROR_STOP=1 -f /tmp/restore-check.sql
}

$startedUtc = [DateTime]::UtcNow
$elapsed = [Diagnostics.Stopwatch]::StartNew()
$migrationFile = $null
$containerStarted = $false
Push-Location $root
try {
    # No published ports, bind mounts, or connections to an existing PostgreSQL server.
    $previousPassword = $env:POSTGRES_PASSWORD
    try {
        $env:POSTGRES_PASSWORD = [Guid]::NewGuid().ToString('N')
        Invoke-Docker run --pull=never --detach --rm --network none --name $container --env POSTGRES_PASSWORD $image | Out-Null
        $containerStarted = $true
    } finally {
        $env:POSTGRES_PASSWORD = $previousPassword
    }

    $deadline = [DateTime]::UtcNow.AddSeconds(45)
    do {
        docker exec $container pg_isready -q -h 127.0.0.1 -U postgres
        $ready = $LASTEXITCODE -eq 0
        if (!$ready) { Start-Sleep -Milliseconds 500 }
    } until ($ready -or [DateTime]::UtcNow -ge $deadline)
    if (!$ready) { throw 'Disposable PostgreSQL did not become ready.' }
    $startupSeconds = $elapsed.Elapsed.TotalSeconds

    Invoke-Docker cp (Join-Path $PSScriptRoot 'postgres-restore-check.sql') "${container}:/tmp/restore-check.sql" | Out-Null
    $sourceEvidence = $null
    $backupSeconds = $null
    if ($Archive) {
        Invoke-Docker cp $archiveFile.FullName "${container}:$backupPath" | Out-Null
    } else {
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
        Invoke-Docker cp $migrationFile.FullName "${container}:/tmp/migrations.sql" | Out-Null
        Invoke-Docker cp (Join-Path $PSScriptRoot 'seed-dev-data.sql') "${container}:/tmp/seed.sql" | Out-Null
        Invoke-Docker exec $container createdb -U postgres --template template0 retailflow_demo
        Invoke-Docker exec $container psql -X -q -U postgres -d postgres -v ON_ERROR_STOP=1 -c "COMMENT ON DATABASE retailflow_demo IS 'RetailFlow disposable development demo v1'"
        Invoke-Docker exec $container psql -X -q -U postgres -d retailflow_demo -v ON_ERROR_STOP=1 -f /tmp/migrations.sql -f /tmp/seed.sql | Out-Null
        $sourceEvidence = Invoke-PracticeSql -Database 'retailflow_demo'
        $backupClock = [Diagnostics.Stopwatch]::StartNew()
        Invoke-Docker exec $container pg_dump -U postgres --format custom --file $backupPath retailflow_demo
        $backupSeconds = [Math]::Round($backupClock.Elapsed.TotalSeconds, 3)
    }

    $archiveHash = ((Invoke-Docker exec $container sha256sum $backupPath) -split '\s+')[0]
    if ($Archive -and $archiveHash -ne $ExpectedSha256) { throw 'The staged archive checksum differs.' }
    Invoke-Docker exec $container pg_restore --list $backupPath | Out-Null
    Invoke-Docker exec $container createdb -U postgres --template template0 $restoreDatabase

    $restoreClock = [Diagnostics.Stopwatch]::StartNew()
    Invoke-Docker exec $container pg_restore -U postgres --single-transaction --exit-on-error --no-owner --no-privileges --dbname $restoreDatabase $backupPath
    $restoreSeconds = $restoreClock.Elapsed.TotalSeconds

    $verificationClock = [Diagnostics.Stopwatch]::StartNew()
    $restoredEvidence = Invoke-PracticeSql -Database $restoreDatabase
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
        startupSeconds = [Math]::Round($startupSeconds, 3)
        backupSeconds = $backupSeconds
        restoreSeconds = [Math]::Round($restoreSeconds, 3)
        verificationSeconds = [Math]::Round($verificationClock.Elapsed.TotalSeconds, 3)
        secondsBeforeCleanup = [Math]::Round($elapsed.Elapsed.TotalSeconds, 3)
        comparedWithSource = [bool]$sourceEvidence
        checks = $results
    } | ConvertTo-Json -Depth 6
} finally {
    try {
        if ($containerStarted) { Invoke-Docker stop $container | Out-Null }
    } finally {
        if ($migrationFile) { Remove-Item -LiteralPath $migrationFile.FullName }
        Pop-Location
    }
}
