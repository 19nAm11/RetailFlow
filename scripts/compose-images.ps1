# Read only the public, immutable references. Never expand local Compose secrets.
function Get-RetailFlowImages {
    $images = @{}
    foreach ($name in 'compose.yaml', 'compose.local-auth.yaml') {
        foreach ($line in Get-Content (Join-Path $PSScriptRoot "../$name")) {
            if ($line -notmatch '^\s*image:') { continue }
            if ($line -cnotmatch '^    image: ((?:[\w.-]+/)*([\w.-]+):[\w.-]+@sha256:[0-9a-f]{64})$') {
                throw "Expected a literal, digest-pinned image in $name"
            }
            $images.Add($Matches[2], $Matches[1])
        }
    }
    foreach ($key in 'postgres','rabbitmq','redis','keycloak','mailpit','dashboard') {
        if (!$images.ContainsKey($key)) { throw "Missing image for $key" }
    }
    $backendImages = @(Get-Content (Join-Path $PSScriptRoot '../compose.backend.yaml') |
        Where-Object { $_ -match '^\s*image:' })
    if ($backendImages.Count -ne 1 -or $backendImages[0].Trim() -cne "image: $($images.postgres)") {
        throw 'The backend migration client must match the pinned PostgreSQL server image.'
    }
    $collector = @(Get-Content (Join-Path $PSScriptRoot '../deploy/observability/Dockerfile') |
        Where-Object { $_ -match '^\s*FROM\b' })
    if ($collector.Count -ne 2 -or
        $collector[0] -cnotmatch '^FROM otel/opentelemetry-collector:[\w.-]+@sha256:[a-f0-9]{64} AS upstream$' -or
        $collector[1] -cnotmatch '^FROM alpine:[\w.-]+@sha256:[a-f0-9]{64}$') {
        throw 'Expected digest-pinned upstream Collector and Alpine stages.'
    }
    $images.Add('collector-base', $collector[1].Substring(5))
    return $images
}
