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
    foreach ($key in 'postgres','rabbitmq','redis','keycloak','mailpit','opentelemetry-collector','dashboard') {
        if (!$images.ContainsKey($key)) { throw "Missing image for $key" }
    }
    return $images
}
