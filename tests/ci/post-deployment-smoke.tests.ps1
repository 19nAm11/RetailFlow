#requires -Version 7.3
param([string]$Image = 'retailflow-staging-smoke:candidate')

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = (Resolve-Path "$PSScriptRoot/../..").Path
. "$root/scripts/compose-images.ps1"
$postgresImage = (Get-RetailFlowImages).postgres
$fixture = (Resolve-Path "$PSScriptRoot/staging-smoke-fixture").Path
$name = 'retailflow-p187-' + [guid]::NewGuid().ToString('N').Substring(0, 10)
$postgres = "$name-pg"
$holder = "$name-lock"
$store = 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'
$previousPostgresPassword = $env:POSTGRES_PASSWORD
$previousPgPassword = $env:PGPASSWORD
$networkCreated = $false
$postgresCreated = $false
$holderCreated = $false
$lock = "(hashtext('retailflow-p187-smoke'), hashtext('$store'))"

function Wait-FixtureLock([string]$Result) {
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds(10)
    do {
        $acquired = docker exec $postgres psql -X -At -U postgres -d retailflow -c "SELECT pg_try_advisory_lock$lock;"
        if ($acquired -eq $Result) { return }
        if ([DateTimeOffset]::UtcNow -ge $deadline) { throw 'Disposable fixture lock did not reach the expected state.' }
        Start-Sleep -Milliseconds 150
    } while ($true)
}

function Invoke-Scenario([string]$Scenario, [string]$Expected, [bool]$Pass, [string]$EnvironmentName = 'staging') {
    $PSNativeCommandUseErrorActionPreference = $false
    $output = docker run --rm --network $name `
        --mount "type=bind,source=$fixture,target=/fixture,readonly" `
        --env "PGHOST=$postgres" --env PGDATABASE=retailflow --env PGUSER=retailflow_smoke `
        --env PGSSLMODE=verify-full --env PGCONNECT_TIMEOUT=4 --env PGPASSWORD `
        --env "SMOKE_ENVIRONMENT=$EnvironmentName" --env CONTAINER_APP_JOB_NAME=rf-demo-staging-smoke `
        --env SMOKE_API_HOST=staging.example.invalid --env SMOKE_API_IP=10.85.0.4 `
        --env SMOKE_AUTH_ISSUER=https://issuer.example.invalid/ --env SMOKE_AUTH_AUDIENCE=staging-fixture `
        --env SMOKE_CLIENT_ID=fixture-client --env SMOKE_CLIENT_SECRET=fixture-secret `
        --env "SMOKE_STORE_ID=$store" --env SMOKE_OTHER_STORE_ID=bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb `
        --env SMOKE_PRODUCT_ID=cccccccc-cccc-cccc-cccc-cccccccccccc --env "SMOKE_TEST_SCENARIO=$Scenario" `
        --entrypoint /bin/sh $Image -ec 'mkdir /tmp/testing-bin; cp /fixture/curl /fixture/psql /fixture/date /tmp/testing-bin/; chmod 755 /tmp/testing-bin/*; export PATH=/tmp/testing-bin:$PATH; exec /bin/sh /usr/local/bin/retailflow-staging-smoke' 2>&1
    $code = $LASTEXITCODE
    $summary = $output -join "`n"
    if (($code -eq 0) -ne $Pass -or !($summary.Contains($Expected)) -or $summary -match 'fixture\.access\.token|fixture-secret') {
        throw "Smoke case $Scenario failed its expectation (exit $code). Output`n$summary"
    }
    if ($Scenario -in 'wrong-fixture','locked','wrong-environment' -and $summary.Contains('Creating cancel order')) {
        throw "Smoke case $Scenario attempted an unexpected mutation."
    }
    if ($Scenario -eq 'uncertain' -and [regex]::Matches($summary, 'Restocking one unit').Count -ne 1) {
        throw 'An uncertain inventory adjustment was retried.'
    }
    Write-Host "Passed smoke case $Scenario."
}

try {
    $env:POSTGRES_PASSWORD = [guid]::NewGuid().ToString('N')
    $env:PGPASSWORD = $env:POSTGRES_PASSWORD
    docker network create --internal $name | Out-Null
    $networkCreated = $true
    docker run --detach --name $postgres --network $name --env POSTGRES_DB=retailflow --env POSTGRES_PASSWORD $postgresImage | Out-Null
    $postgresCreated = $true
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds(45)
    do {
        $PSNativeCommandUseErrorActionPreference = $false
        docker exec $postgres pg_isready -q -h 127.0.0.1 -d retailflow
        $code = $LASTEXITCODE
        $PSNativeCommandUseErrorActionPreference = $true
        if ($code -eq 0) { break }
        if ([DateTimeOffset]::UtcNow -ge $deadline) { throw 'Disposable smoke PostgreSQL did not become ready.' }
        Start-Sleep -Milliseconds 300
    } while ($true)

    Get-Content -LiteralPath "$fixture/receipts.sql" -Raw |
        docker exec -i $postgres psql -X -q -U postgres -d retailflow -v ON_ERROR_STOP=1

    Invoke-Scenario happy 'Stock restored to 2 on hand and 0 reserved.' $true
    Invoke-Scenario restricted 'Readiness is restricted to probe peers.' $true
    Invoke-Scenario wrong-fixture '/api/v1/stores/aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa.' $false
    Invoke-Scenario wrong-environment 'Run write smoke only in the private staging job.' $false -EnvironmentName demo
    Invoke-Scenario uncertain 'No write was automatically retried.' $false

    docker run --detach --name $holder --network $name --env PGPASSWORD --entrypoint /usr/local/bin/psql $Image `
        -X -w -h $postgres -U retailflow_smoke -d retailflow -c "SELECT pg_advisory_lock$lock;" -c '\! sleep 90' | Out-Null
    $holderCreated = $true
    Wait-FixtureLock 'f'
    Invoke-Scenario locked 'Another staging smoke run holds the fixture lock.' $false
    docker rm -f -v $holder | Out-Null
    $holderCreated = $false
    Wait-FixtureLock 't'

    docker exec $postgres psql -X -q -U postgres -d retailflow -v ON_ERROR_STOP=1 `
        -c "DELETE FROM retailflow.processed_messages WHERE event_id = '40000000-0000-0000-0000-000000000004' AND consumer_name = 'retailflow.analytics.orders';"
    Invoke-Scenario missing-receipt 'Timed out waiting for all order and inventory consumer receipts.' $false
} finally {
    try {
        if ($holderCreated) { docker rm -f -v $holder | Out-Null }
        if ($postgresCreated) { docker rm -f -v $postgres | Out-Null }
        if ($networkCreated) { docker network rm $name | Out-Null }
    } finally {
        [Environment]::SetEnvironmentVariable('POSTGRES_PASSWORD', $previousPostgresPassword, 'Process')
        [Environment]::SetEnvironmentVariable('PGPASSWORD', $previousPgPassword, 'Process')
    }
}
