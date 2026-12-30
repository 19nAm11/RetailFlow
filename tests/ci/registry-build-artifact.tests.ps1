#requires -Version 7.3
$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) "registry-artifact-test-$([guid]::NewGuid())"
$null = New-Item -ItemType Directory $root
$script = Join-Path $PSScriptRoot '../../scripts/registry-build-artifact.ps1'
$revision = 'a' * 40
$fixture = @{ loadCount = 0 }
function docker {
    switch ($args[0]) {
        'save' {
            if ($args[1] -cne '--output' -or ($args[3..($args.Count-1)] -join ',') -cne $expectedFixtureImages) {
                throw 'Export picked an unexpected image set.'
            }
            Set-Content -LiteralPath $args[2] 'audited fixture bytes'
        }
        'load' {
            if ($args[1] -cne '--input' -or $args[2] -cne (Join-Path $bundle 'images.tar')) {
                throw 'Unexpected docker load input.'
            }
            $fixture.loadCount++
        }
        default { throw 'Artifact helper attempted an unexpected Docker operation.' }
    }
}
try {
    foreach ($component in 'backend','database-init') {
        $reports = (New-Item -ItemType Directory (Join-Path $root "$component-scans")).FullName
        $bundle = Join-Path $root "$component-bundle"
        $files = if ($component -eq 'backend') { 'api.json','worker.json','scanner.txt' } else { 'db-init.json','scanner.txt','review.sha256' }
        $expectedFixtureImages = if ($component -eq 'backend') { 'retailflow-api:candidate,retailflow-worker:candidate' } else { 'retailflow-db-init:candidate' }
        foreach ($file in $files) { Set-Content -LiteralPath (Join-Path $reports $file) 'fixture report bytes' }
        $digest = & $script -Export -Component $component -Revision $revision -Directory $bundle -ScanDirectory $reports
        $parameters = @{ Import=$true; Component=$component; Revision=$revision; Directory=$bundle; ManifestDigest=$digest }
        $fixture.loadCount = 0
        & $script @parameters
        if ($fixture.loadCount -ne 1) { throw 'A verified artifact was not loaded.' }

        foreach ($failure in 'manifest','archive','scan','extra','revision') {
            $copy = $parameters.Clone()
            $file = switch ($failure) {
                'manifest' { 'manifest.json' }
                'archive' { 'images.tar' }
                'scan' { $files[0] }
                'extra' { 'unexpected.ps1' }
            }
            $original = $null
            if ($file) {
                $changed = Join-Path $bundle $file
                if (Test-Path -LiteralPath $changed) { $original = [IO.File]::ReadAllBytes($changed) }
                Add-Content -LiteralPath $changed 'tampered bytes'
            } else { $copy.Revision = 'b' * 40 }
            try {
                & $script @copy
                throw 'A mismatched bundle unexpectedly passed.'
            } catch {
                if ($_.Exception.Message -notmatch '^Publication artifact') { throw }
            } finally {
                if ($null -ne $original) { [IO.File]::WriteAllBytes($changed,$original) }
                elseif ($file) { Remove-Item -LiteralPath $changed }
            }
            if ($fixture.loadCount -ne 1) { throw 'A mismatched bundle reached Docker.' }
        }
    }
    'Both build artifact formats passed. Tampered image, manifest, scan, extra path and wrong revision were rejected before loading.'
} finally {
    Get-ChildItem -LiteralPath $root -Directory | ForEach-Object {
        Get-ChildItem -LiteralPath $_.FullName -File | Remove-Item
        Remove-Item -LiteralPath $_.FullName
    }
    Remove-Item -LiteralPath $root
}
