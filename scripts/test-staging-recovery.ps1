#requires -Version 7.3
# Run on the approved private recovery runner. PGPASSFILE supplies the observer password.
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-z0-9-]+\.postgres\.database\.azure\.com$')][string]$SourceHost,
    [Parameter(Mandatory)][ValidatePattern('^[a-z0-9-]+\.postgres\.database\.azure\.com$')][string]$RecoveryHost,
    [Parameter(Mandatory)][ValidatePattern('^[a-z][a-z0-9_]{0,62}$')][string]$Observer,
    [Parameter(Mandatory)][guid]$BeforeOrder,
    [Parameter(Mandatory)][guid]$AfterOrder,
    [Parameter(Mandatory)][string]$Baseline
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if ($SourceHost -eq $RecoveryHost -or $BeforeOrder -eq $AfterOrder -or [guid]::Empty -in $BeforeOrder,$AfterOrder) {
    throw 'Require a separate recovery server and two distinct nonempty order markers.'
}
if ($env:PGHOSTADDR -or $env:PGSERVICE -or $env:PGPASSWORD) {
    throw 'Clear connection overrides and use the approved protected password file.'
}
$baselineJson = Get-Content -LiteralPath $Baseline -Raw
$expected = $baselineJson | ConvertFrom-Json -AsHashtable
$connection = "host=$RecoveryHost port=5432 dbname=retailflow sslmode=verify-full sslrootcert=system connect_timeout=10 options=-cdefault_transaction_read_only=on"
$start = [DateTimeOffset]::UtcNow
# Both parameters are typed GUIDs. No shell-provided SQL or connection values enter the query.
$markers = "SELECT EXISTS(SELECT 1 FROM retailflow.orders WHERE id='$BeforeOrder'::uuid), EXISTS(SELECT 1 FROM retailflow.orders WHERE id='$AfterOrder'::uuid);"
$result = @(psql $connection -X -qAtw -U $Observer -v ON_ERROR_STOP=1 -c $markers -f "$PSScriptRoot/postgres-restore-check.sql")
if ($result.Count -ne 2 -or $result[0] -cne 't|f') { throw 'Recovery point marker mismatch or incomplete result.' }
$actual = $result[1] | ConvertFrom-Json -AsHashtable
if ($actual.inventoryChecks -ne 4 -or $actual.migrations.Count -lt 1 -or
    $actual.sampleSha256 -cnotmatch '^[0-9a-f]{64}$' -or $actual.postgresVersion -notmatch '^\d+\.' -or
    ($actual.postgresVersion -split '\.')[0] -ne ($expected.postgresVersion -split '\.')[0]) {
    throw 'Recovery schema, sample or PostgreSQL major is invalid.'
}
foreach ($field in 'inventoryViolations','reservationMismatches','missingReservations','movementViolations','orderTotalViolations') {
    if ($actual[$field] -ne 0) { throw "Recovery invariant failed: $field." }
}
foreach ($field in 'inventoryChecks','stores','products','inventory','orders','orderLines','reservations','movements',
    'outboxEvents','consumerReceipts','sampleSha256','migrations') {
    if ($null -eq $actual[$field] -or ($actual[$field] -join ',') -cne ($expected[$field] -join ',')) {
        throw "Recovery baseline differs for $field."
    }
}
# Preserve the exact PostgreSQL numeric representation even above double precision.
function Read-ConfirmedSales([string]$Json) {
    $doc = [System.Text.Json.JsonDocument]::Parse($Json)
    try { $doc.RootElement.GetProperty('confirmedSales').GetDecimal() }
    finally { $doc.Dispose() }
}
if ((Read-ConfirmedSales $baselineJson) -ne (Read-ConfirmedSales $result[1])) {
    throw 'Recovery baseline differs for confirmedSales.'
}
[ordered]@{
    verifiedUtc = [DateTimeOffset]::UtcNow.ToString('o')
    verificationSeconds = ([DateTimeOffset]::UtcNow - $start).TotalSeconds
    migrations = $actual.migrations.Count
    baselineMatched = $true
    orderMarkersMatched = $true
} | ConvertTo-Json
