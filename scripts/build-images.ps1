#requires -Version 7.3
# Requires a locked restore and a fresh, secret-scanned frontend build.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    if (!(Test-Path frontend/dist/index.html)) { throw 'Build the frontend first.' }
    $context = (New-Item -ItemType Directory "TestResults/images/$([guid]::NewGuid().ToString('N'))").FullName
    foreach ($project in 'Api', 'Worker') {
        $target = $project.ToLowerInvariant()
        dotnet publish "src/RetailFlow.$project" -c Release --no-restore -p:UseAppHost=false -o "$context/$target"
        docker build --file deploy/Dockerfile --target $target --tag "retailflow-${target}:candidate" $context
    }
    docker build --tag retailflow-frontend:candidate frontend
} finally {
    Pop-Location
}
