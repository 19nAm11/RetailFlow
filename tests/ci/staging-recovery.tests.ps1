#requires -Version 7.3
$ErrorActionPreference = 'Stop'
$scriptPath = Join-Path $PSScriptRoot '../../scripts/test-staging-recovery.ps1'
$baseline = New-TemporaryFile
$snapshot = @{
    postgresVersion='18.7'; migrations=@('1','2'); inventoryChecks=4; sampleSha256='a'*64
    stores=1; products=1; inventory=1; orders=1; orderLines=1; reservations=1; movements=2
    outboxEvents=2; consumerReceipts=4; confirmedSales=[decimal]'1000000000000000.01'; inventoryViolations=0
    reservationMismatches=0; missingReservations=0; movementViolations=0; orderTotalViolations=0
}
$options = @{
    SourceHost='source.postgres.database.azure.com'; RecoveryHost='recovery.postgres.database.azure.com'
    Observer='fixture'; BeforeOrder=[guid]::NewGuid(); AfterOrder=[guid]::NewGuid(); Baseline=$baseline.FullName
}
function psql {
    if ($args[0] -notlike 'host=recovery.*sslmode=verify-full*default_transaction_read_only=on' -or
        '-qAtw' -notin $args -or $args[-1] -notlike '*postgres-restore-check.sql') {
        throw 'Unexpected observer connection.'
    }
    if ($case -eq 'point') { 't|t' } else { 't|f' }
    $record = $snapshot.Clone()
    switch ($case) {
        'schema' { $record.migrations = @('2','1') }
        'stock' { $record.reservationMismatches = 1 }
        'line' { $record.orderTotalViolations = 1 }
        'incomplete' { $record.Remove('consumerReceipts') }
        'cent' { $record.confirmedSales += [decimal]'0.01' }
    }
    $record | ConvertTo-Json -Compress
}
try {
    $snapshot | ConvertTo-Json | Set-Content -LiteralPath $baseline.FullName
    $case = 'valid'
    $verified = & $scriptPath @options | ConvertFrom-Json
    if (!$verified.baselineMatched -or !$verified.orderMarkersMatched) { throw 'Missing recovery result.' }
    foreach ($case in 'point','schema','stock','line','incomplete','cent','same') {
        if ($case -eq 'same') { $options.RecoveryHost = $options.SourceHost }
        try { & $scriptPath @options; throw 'Unsafe recovery evidence accepted.' }
        catch { if ($_.Exception.Message -notmatch '^(Recovery (point|baseline|invariant)|Require a separate)') { throw } }
    }
    'Recovery evidence checks passed with simulated observer responses.'
} finally {
    Remove-Item -LiteralPath $baseline.FullName
}
