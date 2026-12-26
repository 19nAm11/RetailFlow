#Requires -Version 7.3
# Run after a Release build. Capture only synthetic loopback processes in memory.
param([scriptblock]$VerifyLocalExport)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$marker = 'private-' + [guid]::NewGuid().ToString('N')

function Assert-Envelope($Record, [string]$Service, [string]$HostEnvironment = 'Development') {
    if ($Record.ServiceName -cne "RetailFlow.$Service" -or $Record.Environment -cne $HostEnvironment -or
        !$Record.Timestamp -or !$Record.Event -or $null -eq $Record.Code -or
        $Record.LogLevel -cnotin @('Trace','Debug','Information','Warning','Error','Critical') -or
        $Record.Operation -cnotmatch '^[A-Za-z]+$' -or
        $Record.TraceId -cnotmatch '^[0-9a-f]{32}$' -or $Record.TraceId -eq ('0' * 32) -or
        [guid]::ParseExact($Record.CorrelationId, 'D') -eq [guid]::Empty) {
        throw "Invalid $Service log envelope."
    }
    $expected = @{ RequestCompleted = 'HttpRequest'; ExpiryScanFailed = 'ExpireOrders'; TopologyFailed = 'VerifyTopology'; HostFailed = 'HostStartup' }
    if ($expected.ContainsKey($Record.Event) -and $Record.Operation -cne $expected[$Record.Event]) {
        throw "Missing $Service operation context."
    }
}

function Test-HostOutput([string]$Service, [switch]$Invalid, [string]$HostedFailure) {
    $info = [Diagnostics.ProcessStartInfo]::new((Get-Command dotnet).Source)
    $info.WorkingDirectory = Join-Path $root "src/RetailFlow.$Service/bin/Release/net10.0"
    $info.ArgumentList.Add("RetailFlow.$Service.dll")
    $info.UseShellExecute = $false
    $info.WindowStyle = 'Hidden'
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.Environment.Clear()
    foreach ($name in @('PATH','SystemRoot','USERPROFILE','LOCALAPPDATA','APPDATA','HOME','TEMP','TMP','DOTNET_ROOT')) {
        $value = [Environment]::GetEnvironmentVariable($name)
        if ($value) { $info.Environment[$name] = $value }
    }
    $settings = $info.Environment
    $profilePath = [IO.Directory]::CreateDirectory((Join-Path $root "TestResults/logging/$marker")).FullName
    foreach ($name in @('APPDATA','LOCALAPPDATA','USERPROFILE','HOME')) { $settings[$name] = $profilePath }
    if ($VerifyLocalExport -and !$Invalid) {
        foreach ($signal in 'logs','traces','metrics') {
            $settings["OTEL_EXPORTER_OTLP_$($signal.ToUpperInvariant())_ENDPOINT"] = "http://127.0.0.1:4318/v1/$signal"
        }
        $settings['OTEL_METRIC_EXPORT_INTERVAL'] = '1000'
        $settings['OTEL_BLRP_SCHEDULE_DELAY'] = '500'
        $settings['OTEL_BSP_SCHEDULE_DELAY'] = '500'
    }
    $settings['DOTNET_ENVIRONMENT'] = 'Development'
    $settings['Database__ConnectionString'] = "Host=127.0.0.1;Port=1;Database=$marker;Username=$marker;Password=$marker;Timeout=1"
    $settings['Messaging__ConnectionUri'] = "amqp://probe:$marker@127.0.0.1:1/probe"
    $settings['Authentication__Authority'] = 'https://127.0.0.1:1'
    $settings['Authentication__Audience'] = $marker
    $settings['Redis__Enabled'] = 'false'
    $settings['Logging__LogLevel__Default'] = 'Debug'
    $settings['Logging__Console__FormatterName'] = 'simple'
    if ($HostedFailure) {
        $settings['DOTNET_ENVIRONMENT'] = 'Production'
        $settings['Deployment__Profile'] = 'staging'
        $settings['Deployment__PostgresHost'] = 'stage-fixture.postgres.database.azure.com'
        $settings['Database__ConnectionString'] = "Host=stage-fixture.postgres.database.azure.com;Database=retailflow;Username=retailflow_api;Password=$marker;SSL Mode=VerifyFull"
        $settings['Authentication__Authority'] = 'https://stage.example.com/'
        switch ($HostedFailure) {
            'Cors' {
                $settings['Cors__AllowedOrigins__0'] = 'https://other.example.com'
                $settings['Readiness__AllowedNetworks__0'] = '10.85.0.0/26'
            }
            'MissingReadiness' { }
            'PublicReadiness' { $settings['Readiness__AllowedNetworks__0'] = '0.0.0.0/1' }
            default { throw 'Unknown hosted startup fixture.' }
        }
    } elseif ($Invalid) { $settings['Operations__ExpiryPollIntervalSeconds'] = $marker }
    if ($Service -eq 'Api') {
        $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
        $listener.Start()
        try { $origin = "http://127.0.0.1:$($listener.LocalEndpoint.Port)" } finally { $listener.Stop() }
        $info.ArgumentList.Add('--urls')
        $info.ArgumentList.Add($origin)
    }

    $process = [Diagnostics.Process]::Start($info)
    $stderr = $process.StandardError.ReadToEndAsync()
    $records = @()
    try {
        $timeout = [Threading.CancellationTokenSource]::new([timespan]::FromSeconds(45))
        try {
            while (!$timeout.IsCancellationRequested) {
                $line = $process.StandardOutput.ReadLineAsync().WaitAsync($timeout.Token).GetAwaiter().GetResult()
                if ($null -eq $line) { break }
                if ($line.Contains($marker)) { throw 'Private value in stdout.' }
                try { $record = $line | ConvertFrom-Json -ErrorAction Stop } catch { throw 'Non-JSON application log.' }
                Assert-Envelope $record $Service $settings['DOTNET_ENVIRONMENT']
                $records += $record.Event
                if ($Invalid) { continue }
                if ($Service -eq 'Api') {
                    if ($record.Event -eq 'HostLifetime' -and $record.Code -eq 14) {
                        $response = Invoke-WebRequest "$origin/api/v1/users/me?access_token=$marker" -NoProxy -SkipHttpErrorCheck -TimeoutSec 10 -Headers @{
                            Cookie = "sid=$marker"; 'X-Correlation-ID' = $marker
                        }
                        if ($response.StatusCode -ne 401) { throw 'Expected authenticated endpoint challenge.' }
                    }
                    if ($record.Event -eq 'RequestCompleted') {
                        if (!$response -or $record.CorrelationId -ne $response.Headers['X-Correlation-ID'][0] -or
                            $record.StatusCode -ne 401 -or $record.Route -ne '/api/v1/users/me') { throw 'Missing safe request fields.' }
                        break
                    }
                } elseif ($records -contains 'ExpiryScanFailed' -and $records -contains 'TopologyFailed') { break }
            }
            if ($VerifyLocalExport -and !$Invalid) {
                & $VerifyLocalExport $Service $marker
            }
        } finally { $timeout.Dispose() }
    } finally {
        if (!$process.HasExited -and !$process.WaitForExit(500)) { $process.Kill() }
        $process.WaitForExit()
        $exit = $process.ExitCode
        $errors = $stderr.GetAwaiter().GetResult()
        $process.Dispose()
    }
    if ($errors.Contains($marker)) { throw 'Private value in stderr.' }
    if ($Invalid) {
        if ($exit -ne 1 -or !$errors.Contains('"Event":"HostFailed"')) { throw 'Expected safe fatal output.' }
        $fatal = $errors | ConvertFrom-Json -ErrorAction Stop
        Assert-Envelope $fatal $Service $settings['DOTNET_ENVIRONMENT']
        if ($fatal.LogLevel -cne 'Critical' -or $fatal.Code -ne 9000 -or $fatal.FailureType -ne 'Configuration') { throw 'Missing fatal classification.' }
    } elseif ($Service -eq 'Api') {
        if ($records -notcontains 'RequestCompleted') { throw 'Missing request record.' }
    } elseif ($records -notcontains 'ExpiryScanFailed' -or $records -notcontains 'TopologyFailed') {
        throw 'Missing Worker failure records.'
    }
    Write-Host "$Service process output passed (invalid configuration = $Invalid)."
}

foreach ($service in @('Api','Worker')) {
    Test-HostOutput $service -Invalid
    Test-HostOutput $service
}
foreach ($gate in 'Cors','MissingReadiness','PublicReadiness') {
    Test-HostOutput Api -Invalid -HostedFailure $gate
}
