#requires -Version 7.3
[CmdletBinding()]
param([switch]$ForPublication)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$scratch = $null
Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    $context = '.'
    $buildOptions = @()
    if ($ForPublication) {
        if (git status --porcelain --untracked-files=all) { throw 'Publication requires a clean checkout.' }
        $revision = git rev-parse --verify HEAD
        if ($revision -cnotmatch '^[0-9a-f]{40}$') { throw 'Expected a full Git commit SHA.' }
        $tempRoot = [IO.Path]::TrimEndingDirectorySeparator((Resolve-Path ([IO.Path]::GetTempPath())).Path)
        $scratch = New-Item -ItemType Directory (Join-Path $tempRoot "retailflow-image-$([Guid]::NewGuid().ToString('N'))")
        $archive = Join-Path $scratch.FullName 'source.zip'
        $context = Join-Path $scratch.FullName 'source'
        git archive --format zip "--output=$archive" $revision
        Expand-Archive -LiteralPath $archive -DestinationPath $context
        $buildOptions = @('--platform', 'linux/amd64', '--label', "org.opencontainers.image.revision=$revision")
    } elseif (!(Test-Path frontend/dist/index.html)) {
        throw 'Build and secret-scan the frontend first.'
    }

    docker build --file (Join-Path $context 'deploy/Dockerfile') --target api --tag retailflow-api:candidate @buildOptions $context
    docker build --file (Join-Path $context 'deploy/worker/Dockerfile') --tag retailflow-worker:candidate @buildOptions $context
    if (!$ForPublication) { docker build --tag retailflow-frontend:candidate frontend }
} finally {
    try {
        if ($scratch) {
            $resolved = (Resolve-Path -LiteralPath $scratch.FullName).Path
            if ($resolved -ne $scratch.FullName -or (Split-Path -Parent $resolved) -ne $tempRoot) {
                throw 'Refusing to remove a build directory outside the intended temporary root.'
            }
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
    } finally {
        Pop-Location
    }
}
