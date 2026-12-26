#requires -Version 7.3
param([string]$Image = 'retailflow-api:candidate', [switch]$StagingTls, [switch]$DemoTls)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if ($DemoTls -and $StagingTls) { throw 'Select one hosted profile.' }
$hosted = $StagingTls -or $DemoTls
$resource = 'retailflow-api-smoke-' + [Guid]::NewGuid().ToString('N')
$scratch = New-Item -ItemType Directory (Join-Path ([IO.Path]::GetTempPath()) $resource)
$certificateFile = Join-Path $scratch.FullName 'localhost.pfx'
$pemFile = Join-Path $scratch.FullName 'certificate.pem'
$keyFile = Join-Path $scratch.FullName 'private-key.pem'
$passwordVariable = 'Kestrel__Endpoints__Https__Certificate__Password'
$previousPassword = [Environment]::GetEnvironmentVariable($passwordVariable)
$containerCreated = $false
$networkCreated = $false
$databaseCreated = $false
$databaseHost = 'retailflow-container-fixture.postgres.database.azure.com'
$database = "$resource-db"
$savedEnv = @{}
foreach ($name in 'Database__ConnectionString','POSTGRES_PASSWORD','API_SMOKE_PASSWORD') {
    $savedEnv[$name] = [Environment]::GetEnvironmentVariable($name)
}
try {
    if (!$IsWindows) { chmod 700 $scratch.FullName }
    $config = docker image inspect --format '{{json .Config}}' $Image | ConvertFrom-Json
    if ($config.User -ne '1654:1654' -or $config.Entrypoint -join ' ' -ne 'dotnet RetailFlow.Api.dll') {
        throw 'Unexpected API image user or entrypoint.'
    }
    if ($config.Env -match '^(Database__|Authentication__|Redis__|Kestrel__|VITE_)') {
        throw 'Deployment-specific configuration is present in the image environment.'
    }
    $sdks = docker run --rm --network none --entrypoint dotnet $Image --list-sdks
    if ($sdks) { throw 'An SDK is present in the runtime image.' }

    # A short-lived certificate for this localhost test only. Never import it into a trust store.
    $key = [Security.Cryptography.RSA]::Create(2048)
    try {
        $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=localhost', $key,
            [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
        if ($DemoTls) {
            $names = [Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder]::new()
            $names.AddDnsName($databaseHost)
            $names.AddIpAddress([ipaddress]::Loopback)
            $request.CertificateExtensions.Add($names.Build())
        }
        $certificate = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-1), [DateTimeOffset]::UtcNow.AddHours(1))
        try {
            if ($hosted) {
                [IO.File]::WriteAllText($pemFile, $certificate.ExportCertificatePem())
                [IO.File]::WriteAllText($keyFile, $key.ExportPkcs8PrivateKeyPem())
            } else {
                $password = [Guid]::NewGuid().ToString('N')
                [IO.File]::WriteAllBytes($certificateFile, $certificate.Export([Security.Cryptography.X509Certificates.X509ContentType]::Pfx, $password))
                [Environment]::SetEnvironmentVariable($passwordVariable, $password)
            }
        } finally { $certificate.Dispose() }
    } finally { $key.Dispose() }
    if (!$IsWindows) {
        if ($hosted) { chmod 644 $pemFile $keyFile } else { chmod 644 $certificateFile }
    }

    docker network create $resource | Out-Null
    $networkCreated = $true
    $subnet = docker network inspect --format '{{(index .IPAM.Config 0).Subnet}}' $resource
    $runOptions = @('--name', $resource, '--network', $resource,
        '--publish', '127.0.0.1::8080', '--publish', '127.0.0.1::8081',
        '--cap-drop=ALL', '--read-only', '--security-opt=no-new-privileges:true', '--pids-limit=256',
        '--tmpfs', '/tmp:nodev,nosuid,noexec', '--tmpfs', '/home/app/.aspnet/DataProtection-Keys:uid=1654,gid=1654,mode=0700',
        '--env', 'Database__ConnectionString=Host=127.0.0.1;Port=1;Database=smoke;Timeout=1',
        '--env', 'Authentication__Authority=https://identity.invalid',
        '--env', 'Authentication__Audience=retailflow-smoke',
        '--env', "Readiness__AllowedNetworks__0=$subnet")
    $runOptions += if ($hosted) {
        $profileName = if ($DemoTls) { 'demo' } else { 'staging' }
        $mount = "/run/$profileName-tls"
        $httpPorts = if ($DemoTls) { '8080' } else { '' }
        $httpsPorts = if ($DemoTls) { '8081' } else { '8080;8081' }
        if ($DemoTls) {
            # The only host using this DNS alias is a disposable, unpublished TLS database.
            . "$PSScriptRoot/../../scripts/compose-images.ps1"
            $postgresImage = (Get-RetailFlowImages).postgres
            $env:POSTGRES_PASSWORD = [guid]::NewGuid().ToString('N')
            $env:API_SMOKE_PASSWORD = [guid]::NewGuid().ToString('N')
            $startup = 'cp /fixture.key /tmp/server.key && chown postgres /tmp/server.key && chmod 600 /tmp/server.key && exec docker-entrypoint.sh postgres -c ssl=on -c ssl_cert_file=/fixture.pem -c ssl_key_file=/tmp/server.key'
            docker run -d --name $database --network $resource --network-alias $databaseHost --env POSTGRES_PASSWORD --env POSTGRES_DB=retailflow `
                --mount "type=bind,source=$pemFile,target=/fixture.pem,readonly" --mount "type=bind,source=$keyFile,target=/fixture.key,readonly" `
                --entrypoint sh $postgresImage -ec $startup | Out-Null
            $databaseCreated = $true
            $env:Database__ConnectionString = "Host=$databaseHost;Database=retailflow;Username=retailflow_api;Password=$env:API_SMOKE_PASSWORD;SSL Mode=VerifyFull;Root Certificate=$mount/certificate.pem;Timeout=2"
            @('--env', 'Database__ConnectionString')
        } else {
            @('--add-host', "${databaseHost}:127.0.0.1",
              '--env', "Database__ConnectionString=Host=$databaseHost;Port=5432;Database=retailflow;Username=retailflow_api;Password=fixture;SSL Mode=VerifyFull;Timeout=1")
        }
        @('--mount', "type=bind,source=$pemFile,target=$mount/certificate.pem,readonly",
            '--mount', "type=bind,source=$keyFile,target=$mount/private-key.pem,readonly",
            '--add-host', 'stage.example.com:127.0.0.1',
            '--env', "Deployment__Profile=$profileName", '--env', "Deployment__PostgresHost=$databaseHost",
            '--env', 'Authentication__Authority=https://stage.example.com/',
            '--env', "ASPNETCORE_HTTP_PORTS=$httpPorts", '--env', "ASPNETCORE_HTTPS_PORTS=$httpsPorts",
            '--env', "Kestrel__Certificates__Default__Path=$mount/certificate.pem",
            '--env', "Kestrel__Certificates__Default__KeyPath=$mount/private-key.pem")
    } else {
        @('--mount', "type=bind,source=$certificateFile,target=/run/retailflow-test.pfx,readonly",
            '--env', $passwordVariable,
            '--env', 'Kestrel__Endpoints__Https__Url=https://+:8080',
            '--env', 'Kestrel__Endpoints__Https__Certificate__Path=/run/retailflow-test.pfx',
            '--env', 'Kestrel__Endpoints__Http__Url=http://+:8081')
    }
    if ($DemoTls) { $runOptions += @('--env', 'Deployment__IngressProxyCidrs=127.0.0.1/32') }
    docker create @runOptions $Image | Out-Null
    $containerCreated = $true
    docker start $resource | Out-Null

    $tlsPort = if ($DemoTls) { '8081/tcp' } else { '8080/tcp' }
    $https = 'https://' + (docker port $resource $tlsPort)
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    do {
        try {
            $live = Invoke-WebRequest "$https/health/live" -SkipCertificateCheck -SkipHttpErrorCheck -NoProxy -TimeoutSec 3
            break
        } catch [System.Net.Http.HttpRequestException] {
            if ((docker inspect --format '{{.State.Running}}' $resource) -ne 'true') { throw 'The API exited during startup.' }
            if ([DateTime]::UtcNow -ge $deadline) { throw }
            Start-Sleep -Milliseconds 250
        }
    } while ($true)
    if ($live.StatusCode -ne 200 -or ($live.Content | ConvertFrom-Json).status -ne 'ok') {
        throw "Unexpected liveness response: HTTP $($live.StatusCode)."
    }
    $probeBase = if ($StagingTls) { 'https://' + (docker port $resource 8081/tcp) } else { $https }
    if ($DemoTls) {
        $business = Invoke-WebRequest "$https/api/v1/users/me" -SkipCertificateCheck -SkipHttpErrorCheck -NoProxy -TimeoutSec 5
        $direct = 'http://' + (docker port $resource 8080/tcp)
        $forged = Invoke-WebRequest "$direct/api/v1/users/me" -Headers @{'X-Forwarded-Proto'='https'} -SkipHttpErrorCheck -NoProxy -TimeoutSec 5
        if ($business.StatusCode -ne 404 -or $forged.StatusCode -ne 400) { throw 'Demo listener isolation failed.' }
        # Only the sidecar shares loopback with the API. Reuse the pinned build image for curl.
        $sdk = (Get-Content "$PSScriptRoot/../../deploy/Dockerfile" | Where-Object { $_ -like 'FROM *dotnet/sdk:*' }).Split(' ')[1]
        foreach ($case in @(
            @{ path = '/api/v1/users/me'; scheme = 'https'; expected = '401' }
            @{ path = '/api/v1/users/me'; scheme = 'http'; expected = '400' }
            @{ path = '/api/v1/users/me'; scheme = 'http, https'; expected = '400' }
            @{ path = '/api/v1/health/live'; scheme = 'https'; expected = '404' }
            @{ path = '/api/v1/health/ready'; scheme = 'https'; expected = '404' }
        )) {
            $response = docker run --rm --network "container:$resource" --entrypoint curl $sdk -sSi --max-time 5 `
                -H "X-Forwarded-Proto: $($case.scheme)" "http://127.0.0.1:8080$($case.path)"
            $status = $response[0].Split(' ')[1]
            if ($status -cne $case.expected) { throw "Demo $($case.path) expected $($case.expected), received $status." }
            if ($status -eq '401' -and (!($response -match '^WWW-Authenticate: Bearer') -or
                !($response -match '^X-Correlation-ID: .+') -or !($response -match '^Content-Type: application/problem\+json') -or
                ($response[-1] | ConvertFrom-Json).code -cne 'authentication-required')) {
                throw 'The API challenge does not match the frontend preflight contract.'
            }
        }
    } elseif ($StagingTls) {
        $probeLive = Invoke-WebRequest "$probeBase/health/live" -SkipCertificateCheck -SkipHttpErrorCheck -NoProxy -TimeoutSec 5
        if ($probeLive.StatusCode -ne 200) { throw 'The staging HTTPS liveness probe did not return HTTP 200.' }
        $probeBusiness = Invoke-WebRequest "$probeBase/api/v1/users/me" -SkipCertificateCheck -SkipHttpErrorCheck -NoProxy -TimeoutSec 5
        $apiBusiness = Invoke-WebRequest "$https/api/v1/users/me" -SkipCertificateCheck -SkipHttpErrorCheck -NoProxy -TimeoutSec 5
        if ($probeBusiness.StatusCode -ne 404 -or $apiBusiness.StatusCode -ne 401) {
            throw 'The staging API must block business routes on the probe port and require authentication on the API port.'
        }
    }
    $ready = Invoke-WebRequest "$probeBase/health/ready" -SkipCertificateCheck -SkipHttpErrorCheck -NoProxy -TimeoutSec 5
    if ($ready.StatusCode -ne 503) { throw "Expected HTTP 503 with unavailable PostgreSQL, got $($ready.StatusCode)." }
    if ($DemoTls) {
        # Before migration the API role cannot serve traffic. Require recovery without restarting the API.
        $env:Database__ConnectionString = 'Host=127.0.0.1;Port=1;Database=offline_probe_test;Username=offline'
        $sql = Join-Path $scratch.FullName 'migration.sql'
        dotnet ef migrations script 0 --idempotent -c RetailFlowDbContext --configuration Release --project src/RetailFlow.Infrastructure `
            --startup-project src/RetailFlow.Api --output $sql -- --environment Development
        docker exec $database sh -ec 'for i in $(seq 1 30); do pg_isready -q -h 127.0.0.1 -U postgres -d retailflow && exit 0; sleep 1; done; exit 1'
        docker cp $sql "${database}:/tmp/migrations.sql"
        docker cp scripts/database-roles.sql "${database}:/tmp/roles.sql"
        docker cp scripts/database-runtime-grants.sql "${database}:/tmp/grants.sql"
        docker exec $database psql -Xq -U postgres -d retailflow -v ON_ERROR_STOP=1 -f /tmp/migrations.sql -f /tmp/roles.sql `
            -c 'SET ROLE retailflow_migrator' -f /tmp/grants.sql | Out-Null
        @'
\getenv api_password API_SMOKE_PASSWORD
ALTER ROLE retailflow_api PASSWORD :'api_password';
'@ | docker exec -i --env API_SMOKE_PASSWORD $database psql -Xq -U postgres -d retailflow -v ON_ERROR_STOP=1
        $ready = Invoke-WebRequest "$probeBase/health/ready" -SkipCertificateCheck -SkipHttpErrorCheck -NoProxy -TimeoutSec 5
        if ($ready.StatusCode -ne 200) { throw "Demo readiness after migration returned $($ready.StatusCode)." }
    }
    $http = 'http://' + (docker port $resource 8081/tcp)
    if ($hosted) {
        try {
            $plain = Invoke-WebRequest "$http/health/live" -SkipHttpErrorCheck -NoProxy -TimeoutSec 3
        } catch [System.Net.Http.HttpRequestException] {
            $plain = $null
        }
        if ($plain -and $plain.StatusCode -lt 400) { throw 'The HTTPS probe accepted plaintext HTTP.' }
    } else {
        $plain = Invoke-RestMethod "$http/health/live" -StatusCodeVariable plainStatus -SkipHttpErrorCheck -NoProxy -TimeoutSec 3
        if ($plainStatus -ne 400 -or $plain.code -ne 'https-required') {
            throw "Expected HTTP 400 (https-required) in Production, got HTTP $plainStatus."
        }
    }
    $identity = @(docker top $resource -eo pid,uid,gid)
    if ($identity.Count -ne 2 -or $identity[1] -notmatch '^\s*\d+\s+1654\s+1654\s*$') {
        throw 'The API process is not running as UID and GID 1654.'
    }

    $appDirectory = Join-Path $scratch.FullName 'app'
    docker cp "${resource}:/app" $appDirectory
    $files = Get-ChildItem -LiteralPath $appDirectory -File -Recurse -Force
    if ($files | Where-Object { $_.Name -notmatch '^.+\.(dll|deps\.json|runtimeconfig\.json|staticwebassets\.endpoints\.json)$|^appsettings\.json$' }) {
        throw 'Unexpected files in the runtime application directory.'
    }
    $settings = Get-Content -LiteralPath (Join-Path $appDirectory 'appsettings.json') -Raw | ConvertFrom-Json
    if ($settings.Database.ConnectionString -or $settings.Authentication.Authority -or
        $settings.Authentication.Audience -or $settings.Redis.ConnectionString) { throw 'Runtime settings are populated in the image.' }
    docker image inspect --format 'Image {{.Id}} ({{.Os}}/{{.Architecture}}, {{.Size}} bytes)' $Image
    if ($DemoTls) {
        Write-Host 'UID:GID 1654:1654. Demo HTTPS live 200, readiness 503 before migration and 200 after TLS database initialization, plaintext refused. Trusted HTTPS reached JWT 401, invalid forwarding 400, crossed routes 404.'
    } elseif ($StagingTls) {
        Write-Host 'UID:GID 1654:1654. Staging PEM TLS on both ports, liveness 200, unavailable PostgreSQL readiness 503, plaintext refused, and business routes denied on the probe port.'
    } else {
        Write-Host 'UID:GID 1654:1654. HTTPS liveness 200, unavailable PostgreSQL readiness 503, plain HTTP 400. Runtime image checks passed.'
    }
} finally {
    [Environment]::SetEnvironmentVariable($passwordVariable, $previousPassword)
    foreach ($name in $savedEnv.Keys) { [Environment]::SetEnvironmentVariable($name, $savedEnv[$name]) }
    try {
        if ($containerCreated) { docker rm -f -v $resource | Out-Null }
        if ($databaseCreated) { docker rm -f -v $database | Out-Null }
        if ($networkCreated) { docker network rm $resource | Out-Null }
    } finally {
        # Delete only the files created by this test and their enclosing temporary directory.
        $verifiedScratch = (Resolve-Path -LiteralPath $scratch.FullName).Path
        if ($verifiedScratch -eq (Join-Path ([IO.Path]::GetTempPath()) $resource)) {
            Remove-Item -LiteralPath $verifiedScratch -Recurse -Force
        }
    }
}
