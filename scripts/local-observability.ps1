#Requires -Version 7.3
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Start', 'Login', 'Status', 'Stop')]
    [string]$Action
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = (Resolve-Path "$PSScriptRoot/..").Path
# Rendering the base model requires a bootstrap value even for targeted service startup.
# Use a separate Compose project and an empty env file to leave the application's credentials private.
$empty = New-TemporaryFile
$previous = $env:POSTGRES_PASSWORD
try {
    $env:POSTGRES_PASSWORD = [guid]::NewGuid().ToString('N')
    $dc = @('compose', '-p', 'retailflow-observability', '--env-file', $empty.FullName,
        '-f', "$root/compose.yaml", '--profile', 'observability')
    switch ($Action) {
        'Start' {
            docker @dc up -d collector dashboard
            Write-Host 'Use the Login action to retrieve the dashboard URL privately.'
        }
        'Status' { docker @dc ps collector dashboard }
        'Login' {
            $line = docker @dc logs --no-color --no-log-prefix dashboard |
                Where-Object { $_ -match '/login\?t=' } | Select-Object -Last 1
            if (!$line) { throw 'No login URL yet. Check Status and retry after the dashboard starts.' }
            Write-Host $line
        }
        'Stop' { docker @dc down --timeout 10 }
    }
} finally {
    $env:POSTGRES_PASSWORD = $previous
    Remove-Item -LiteralPath $empty.FullName
}
