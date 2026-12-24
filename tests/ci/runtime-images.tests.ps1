#requires -Version 7.3
# No external accounts or data. Test startup, transport enforcement and static routing only.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$flags = @('run','-d','--cap-drop=ALL','--read-only','--security-opt=no-new-privileges:true',
    '--tmpfs','/tmp:nodev,nosuid,noexec','--pids-limit=256')
$containers = @()
try {
    foreach ($name in 'frontend','api','worker') {
        $options = switch ($name) {
            frontend { @('-p','127.0.0.1::8080') }
            api {
                @('-p','127.0.0.1::8080',
                    '--env','Database__ConnectionString=Host=127.0.0.1;Database=smoke',
                    '--env','Authentication__Authority=https://identity.invalid',
                    '--env','Authentication__Audience=retailflow-smoke',
                    '--tmpfs','/home/app/.aspnet/DataProtection-Keys:uid=1654,gid=1654,mode=0700')
            }
            worker {
                @('--network=none','--env','Database__ConnectionString=Host=127.0.0.1;Database=smoke',
                    '--env','Messaging__ConnectionUri=amqp://127.0.0.1')
            }
        }
        $id = docker @flags @options "retailflow-${name}:candidate"
        $containers += $id
        if ($name -eq 'worker') { continue }
        $base = 'http://' + (docker port $id 8080/tcp)
        $path = if ($name -eq 'api') { '/api/v1/health/live' } else { '/demo/inventory' }
        $deadline = [datetime]::UtcNow.AddSeconds(30)
        do {
            try {
                $response = Invoke-RestMethod -StatusCodeVariable status "$base$path" -TimeoutSec 3 -SkipHttpErrorCheck
                if ($name -eq 'frontend' -and $status -eq 200) { break }
                if ($name -eq 'api' -and $status -eq 400 -and
                    $response.code -eq 'https-required') { break }
            } catch [System.Net.Http.HttpRequestException] {}
            if ([datetime]::UtcNow -gt $deadline) { throw "$name startup failed" }
            Start-Sleep -Milliseconds 250
        } while ($true)
        if ($name -eq 'frontend') {
            $miss = Invoke-WebRequest "$base/api/v1/stores" -SkipHttpErrorCheck
            if ($miss.StatusCode -ne 404) { throw 'API path rewritten to SPA.' }
        }
        Write-Host "$name $path returned $status"
    }
    # Exercise the Worker entrypoint and verify it stays up with unavailable dependencies.
    Start-Sleep -Seconds 3
    foreach ($id in $containers) {
        if ((docker inspect --format '{{.State.Running}}' $id) -ne 'true') {
            throw 'A runtime exited during startup.'
        }
    }
    Write-Host 'All three runtimes stayed up under read-only, capability-free constraints.'
} finally {
    foreach ($id in $containers) { docker rm -f -v $id | Out-Null }
}
