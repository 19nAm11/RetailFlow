#Requires -Version 7.3
# Opt-in only. Use the built Release API and Worker with synthetic loopback settings.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$project = 'retailflow-telemetry-' + [guid]::NewGuid().ToString('N')
$dc = @('compose', '-p', $project, '-f', "$root/compose.yaml", '--profile', 'observability')
$token = [guid]::NewGuid().ToString('N')
$headers = @{ 'x-api-key' = $token }
$dashboard = 'http://127.0.0.1:18888/api/telemetry'
# Set only an ephemeral dashboard API key for this disposable project. Never print login URLs.
$override = @"
services:
  dashboard:
    environment:
      DASHBOARD__API__PRIMARYAPIKEY: "$token"
"@
function Read-Signal([string]$Path) {
    $response = Invoke-WebRequest "$dashboard/$Path" -Headers $headers -NoProxy -TimeoutSec 4
    if ($response.Content -is [byte[]]) { return [Text.Encoding]::UTF8.GetString($response.Content) }
    return $response.Content
}

$verify = {
    param($service, $privateValue)
    $event = if ($service -eq 'Api') { 'RequestCompleted' } else { 'TopologyFailed' }
    $expectedSpan = if ($service -eq 'Api') { '/api/v1/users/me' } else { 'outbox.dispatch' }
    $deadline = [DateTime]::UtcNow.AddSeconds(35)
    do {
        $logs = Read-Signal logs
        $spans = Read-Signal spans
        if ($logs.Contains($privateValue) -or $spans.Contains($privateValue)) { throw 'Synthetic private value reached the dashboard.' }
        if ($logs.Contains($event) -and $logs.Contains("RetailFlow.$service") -and
            $spans.Contains($expectedSpan) -and $spans.Contains("RetailFlow.$service")) {
            Write-Host "Verified $service structured logs and spans in the dashboard."
            return
        }
        Start-Sleep -Milliseconds 500
    } while ([DateTime]::UtcNow -lt $deadline)
    Write-Host "Service $service event match: $($logs.Contains($event)), span match: $($spans.Contains($expectedSpan))"
    throw "Dashboard did not receive the expected $service logs and spans."
}

$previous = $env:POSTGRES_PASSWORD
try {
    # The base model requires this interpolation even though PostgreSQL is never started.
    $env:POSTGRES_PASSWORD = [guid]::NewGuid().ToString('N')
    $override | docker @dc -f - up -d dashboard collector
    $deadline = [DateTime]::UtcNow.AddSeconds(40)
    do {
        try {
            $challenge = Invoke-WebRequest "$dashboard/resources" -NoProxy -SkipHttpErrorCheck -TimeoutSec 2
            if ($challenge.StatusCode -ne 401) { throw 'Expected protected dashboard API.' }
            $null = Read-Signal resources
            break
        } catch [System.Net.Http.HttpRequestException] {
            if ([DateTime]::UtcNow -ge $deadline) { throw }
            Start-Sleep -Milliseconds 500
        }
    } while ($true)

    # The resource below emits only a gauge. Its presence verifies the metrics pipeline.
    $payload = @{
        resourceMetrics = @(@{
            resource = @{ attributes = @(@{ key = 'service.name'; value = @{ stringValue = $project } }) }
            scopeMetrics = @(@{ metrics = @(@{
                name = 'retailflow.test.gauge'
                gauge = @{ dataPoints = @(@{ timeUnixNano = ([DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() * 1000000).ToString(); asInt = '1' }) }
            }) })
        })
    } | ConvertTo-Json -Depth 14 -Compress
    $null = Invoke-WebRequest 'http://127.0.0.1:4318/v1/metrics' -Method Post -NoProxy -ContentType 'application/json' -Body $payload
    & "$PSScriptRoot/operational-logging.tests.ps1" -VerifyLocalExport $verify
    if (!(Read-Signal resources).Contains($project)) { throw 'Metric-only resource missing from the dashboard.' }
    Write-Host 'Verified an independent metric resource through the Collector.'
} finally {
    try { docker @dc down --timeout 5 } finally { $env:POSTGRES_PASSWORD = $previous }
}
