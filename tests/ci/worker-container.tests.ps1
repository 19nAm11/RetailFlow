#requires -Version 7.3
param([string]$Image = 'retailflow-worker:candidate')

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$repo = (Resolve-Path "$PSScriptRoot/../..").Path
. "$repo/scripts/compose-images.ps1"
$images = Get-RetailFlowImages
$network = 'retailflow-worker-smoke-' + [Guid]::NewGuid().ToString('N').Substring(0, 12)
$postgres = "$network-postgres"
$broker = "$network-broker"
$worker = "$network-app"
$containers = [Collections.Generic.List[string]]::new()
$connectionKeys = @('POSTGRES_PASSWORD', 'RABBITMQ_DEFAULT_PASS', 'WORKER_SMOKE_PASSWORD',
    'Database__ConnectionString', 'Messaging__ConnectionUri')
$previous = @{}
foreach ($key in $connectionKeys) { $previous[$key] = [Environment]::GetEnvironmentVariable($key) }

function Invoke-Docker {
    & docker @args
    if ($LASTEXITCODE -ne 0) { throw "Docker $($args[0]) failed (exit $LASTEXITCODE)." }
}

function Wait-For([string]$Label, [scriptblock]$Check, [int]$Seconds = 60) {
    $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
    do {
        if (& $Check) { return }
        Start-Sleep -Milliseconds 400
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Timed out waiting for $Label."
}

$migration = New-TemporaryFile
$networkCreated = $false
Push-Location $repo
try {
    $config = Invoke-Docker image inspect --format '{{json .Config}}' $Image | ConvertFrom-Json
    if ($config.User -ne '1654:1654' -or $config.StopSignal -ne 'SIGTERM' -or
        ($config.Entrypoint -join ' ') -ne 'dotnet RetailFlow.Worker.dll' -or $config.ExposedPorts -or
        ($config.Env -match '^(Database__|Messaging__|Redis__)')) { throw 'Unexpected Worker runtime image configuration.' }
    $sdks = Invoke-Docker run --rm --network none --entrypoint dotnet $Image --list-sdks
    if ($sdks) { throw 'The Worker runtime contains a .NET SDK.' }

    Invoke-Docker network create --internal $network | Out-Null
    $networkCreated = $true
    $env:POSTGRES_PASSWORD = [Guid]::NewGuid().ToString('N')
    $env:RABBITMQ_DEFAULT_PASS = [Guid]::NewGuid().ToString('N')
    $env:WORKER_SMOKE_PASSWORD = [Guid]::NewGuid().ToString('N')
    Invoke-Docker run -d --name $postgres --network $network --network-alias postgres --env POSTGRES_PASSWORD --env POSTGRES_DB=retailflow $images.postgres | Out-Null
    $containers.Add($postgres)
    Invoke-Docker run -d --name $broker --network $network --network-alias rabbitmq --env RABBITMQ_DEFAULT_USER=topology_operator --env RABBITMQ_DEFAULT_PASS --env RABBITMQ_DEFAULT_VHOST=retailflow $images.rabbitmq | Out-Null
    $containers.Add($broker)
    Wait-For 'PostgreSQL TCP startup' { docker exec $postgres pg_isready -q -h 127.0.0.1 -d retailflow; $LASTEXITCODE -eq 0 }

    # Generate SQL offline, then apply it only inside this test's PostgreSQL container.
    $env:Database__ConnectionString = 'Host=127.0.0.1;Port=1;Database=offline_worker_test;Username=offline'
    dotnet ef migrations script 0 --idempotent -c RetailFlowDbContext --configuration Release --project src/RetailFlow.Infrastructure --startup-project src/RetailFlow.Api --output $migration.FullName -- --environment Development
    if ($LASTEXITCODE -ne 0) { throw 'Offline migration generation failed.' }
    Invoke-Docker cp $migration.FullName "${postgres}:/tmp/migrations.sql"
    Invoke-Docker cp scripts/database-roles.sql "${postgres}:/tmp/roles.sql"
    Invoke-Docker cp scripts/database-runtime-grants.sql "${postgres}:/tmp/grants.sql"
    Invoke-Docker exec $postgres psql -Xq -U postgres -d retailflow -v ON_ERROR_STOP=1 -f /tmp/migrations.sql -f /tmp/roles.sql -c 'SET ROLE retailflow_migrator' -f /tmp/grants.sql | Out-Null
    @'
\getenv worker_password WORKER_SMOKE_PASSWORD
ALTER ROLE retailflow_worker PASSWORD :'worker_password';
'@ | docker exec -i --env WORKER_SMOKE_PASSWORD $postgres psql -Xq -U postgres -d retailflow -v ON_ERROR_STOP=1
    if ($LASTEXITCODE -ne 0) { throw 'Could not set the disposable PostgreSQL Worker password.' }

    Wait-For 'RabbitMQ listener' { docker exec $broker rabbitmq-diagnostics -q check_port_connectivity *> $null; $LASTEXITCODE -eq 0 }
    $env:Messaging__ConnectionUri = "amqp://topology_operator:$($env:RABBITMQ_DEFAULT_PASS)@rabbitmq:5672/retailflow"
    Invoke-Docker run --rm --network $network --env Messaging__ConnectionUri $Image declare-topology
    Invoke-Docker exec --env WORKER_SMOKE_PASSWORD $broker sh -ec 'rabbitmqctl -q add_user retailflow_worker "$WORKER_SMOKE_PASSWORD"' | Out-Null
    $permissions = (Get-Content config/rabbitmq/permissions.json -Raw | ConvertFrom-Json).worker
    Invoke-Docker exec $broker rabbitmqctl -q set_permissions -p retailflow retailflow_worker $permissions.configure $permissions.write $permissions.read | Out-Null

    $env:Database__ConnectionString = "Host=postgres;Database=retailflow;Username=retailflow_worker;Password=$($env:WORKER_SMOKE_PASSWORD)"
    $env:Messaging__ConnectionUri = "amqp://retailflow_worker:$($env:WORKER_SMOKE_PASSWORD)@rabbitmq:5672/retailflow"
    Invoke-Docker run -d --name $worker --network $network --read-only --cap-drop ALL --security-opt no-new-privileges:true --tmpfs '/tmp:nodev,nosuid,noexec' --pids-limit 256 --stop-timeout 40 --env Database__ConnectionString --env Messaging__ConnectionUri --env 'Logging__LogLevel__RetailFlow.Worker.MessagingMonitor=Debug' $Image | Out-Null
    $containers.Add($worker)
    Wait-For 'the PostgreSQL sample and both RabbitMQ subscriptions' {
        $logs = (Invoke-Docker logs $worker 2>&1) -join "`n"
        $logs -match 'OutboxSample' -and $logs -match 'TopologyVerified' -and
            $logs -match 'ConsumerStarted[^\r\n]+retailflow\.audit\.events' -and
            $logs -match 'ConsumerStarted[^\r\n]+retailflow\.analytics\.orders'
    }
    $identity = @(Invoke-Docker top $worker -eo 'pid,uid,gid')
    if ($identity.Count -ne 2 -or $identity[1] -notmatch '^\s*\d+\s+1654\s+1654\s*$') { throw 'Unexpected Worker process identity.' }

    # Force an in-flight database lock wait before SIGTERM. The isolated fixture is discarded afterward.
    Invoke-Docker exec -d $postgres psql -Xq -U postgres -d retailflow -v ON_ERROR_STOP=1 -c 'BEGIN; LOCK TABLE retailflow.outbox_events IN ACCESS EXCLUSIVE MODE; SELECT pg_sleep(90); ROLLBACK;'
    Wait-For 'an in-flight Worker lock wait' {
        (Invoke-Docker exec $postgres psql -XAt -U postgres -d retailflow -c "SELECT EXISTS (SELECT FROM pg_stat_activity WHERE usename = 'retailflow_worker' AND wait_event_type = 'Lock')") -eq 't'
    } 20
    $shutdown = [Diagnostics.Stopwatch]::StartNew()
    Invoke-Docker stop $worker | Out-Null
    $shutdown.Stop()
    if ((Invoke-Docker inspect --format '{{.State.ExitCode}}' $worker) -ne '0' -or $shutdown.Elapsed.TotalSeconds -ge 40) {
        throw 'Worker did not exit cleanly within the SIGTERM grace period.'
    }
    Wait-For 'RabbitMQ connections and PostgreSQL sessions to close' {
        $brokerConnections = @(Invoke-Docker exec $broker rabbitmqctl --quiet list_connections user)
        $databaseSessions = Invoke-Docker exec $postgres psql -XAt -U postgres -d retailflow -c "SELECT count(*) FROM pg_stat_activity WHERE usename = 'retailflow_worker'"
        $brokerConnections -notcontains 'retailflow_worker' -and $databaseSessions -eq '0'
    } 15
    'Worker verified at UID:GID 1654:1654 with restricted PostgreSQL and RabbitMQ accounts.'
    'SIGTERM cancelled an active database wait and closed both dependency connections with exit 0 in {0:F2} s.' -f $shutdown.Elapsed.TotalSeconds
} finally {
    foreach ($key in $connectionKeys) { [Environment]::SetEnvironmentVariable($key, $previous[$key]) }
    for ($index = $containers.Count - 1; $index -ge 0; $index--) {
        docker rm -f -v $containers[$index] | Out-Null
    }
    if ($networkCreated) { docker network rm $network | Out-Null }
    Remove-Item -LiteralPath $migration.FullName
    Pop-Location
}
