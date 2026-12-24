#Requires -Version 7.3
# Windows development only. Return the directory, never credentials.
[CmdletBinding()]
param([switch]$Migrate)

$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'The local Keycloak launcher requires Windows.' }
$profileRoot = [Environment]::GetFolderPath('LocalApplicationData')
if (!$profileRoot -or $profileRoot -ne $env:LOCALAPPDATA) { throw 'Expected the current Windows local app data directory.' }
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$legacy = Join-Path $repo 'secrets/local-auth'
$parent = Join-Path $profileRoot 'RetailFlow'
$store = Join-Path $parent 'local-auth'
if ($store.StartsWith("$repo\", [StringComparison]::OrdinalIgnoreCase)) { throw 'Local credentials must be outside the checkout.' }

function Assert-OrdinaryPath([string]$Path) {
    if ((Test-Path -LiteralPath $Path) -and
        ((Get-Item -Force -LiteralPath $Path).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Secret paths must not use junctions or symbolic links.'
    }
}
foreach ($path in @($parent, $store, "$store/tls", "$repo/secrets", $legacy, "$legacy/tls")) {
    Assert-OrdinaryPath $path
}

$files = @('.env', 'mailpit-auth', 'manager-login.txt', 'tls/localhost.key', 'tls/localhost.pem', 'tls/localhost.pfx')
$pending = foreach ($name in $files) {
    $source = Join-Path $legacy $name
    $destination = Join-Path $store $name
    Assert-OrdinaryPath $source
    Assert-OrdinaryPath $destination
    if (Test-Path -LiteralPath $source -PathType Leaf) {
        if (!$Migrate) { throw 'Stop local services, then run scripts/local-secret-store.ps1 -Migrate before Setup.' }
        if (Test-Path -LiteralPath $destination) { throw 'Both secret locations contain a file with the same name. Refusing to overwrite.' }
        $name
    }
}

$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User
if (!(Test-Path -LiteralPath $store)) {
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
        $sid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
    [IO.FileSystemAclExtensions]::Create([IO.DirectoryInfo]::new($store), $acl)
}
$security = Get-Acl -LiteralPath $store
$rules = $security.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])
if (!$security.AreAccessRulesProtected -or $rules.Count -ne 1 -or $rules[0].IdentityReference -ne $sid) {
    throw 'The RetailFlow secret directory must be private to the current user.'
}

if ($pending) {
    if (!(Test-Path -LiteralPath "$legacy/.env") -and !(Test-Path -LiteralPath "$store/.env")) {
        throw 'Missing local stack configuration. No files moved.'
    }
    [IO.Directory]::CreateDirectory("$store/tls") | Out-Null
    foreach ($name in $pending) {
        $source = Join-Path $legacy $name
        $destination = Join-Path $store $name
        # Copy first so permissions inherit from the new directory, then verify before removing the original.
        $digest = (Get-FileHash -LiteralPath $source).Hash
        [IO.File]::Copy($source, $destination, $false)
        if ((Get-FileHash -LiteralPath $destination).Hash -ne $digest) { throw 'Local secret copy verification failed.' }
        $copiedRules = (Get-Acl -LiteralPath $destination).GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])
        if ($copiedRules.Count -ne 1 -or $copiedRules[0].IdentityReference -ne $sid) { throw 'Unexpected secret file permissions.' }
        Remove-Item -LiteralPath $source -Force
    }
}
if ($Migrate) {
    $browser = Join-Path $repo 'frontend/.env.development.local'
    Assert-OrdinaryPath $browser
    if (Test-Path -LiteralPath $browser -PathType Leaf) {
        $original = [IO.File]::ReadAllText($browser)
        $updated = $original -replace '(?m)^(DEV_TLS_(?:CERT|KEY)_FILE=)\.\./secrets/local-auth/tls/', '$1$${LOCALAPPDATA}/RetailFlow/local-auth/tls/'
        if ($updated -cne $original) { [IO.File]::WriteAllText($browser, $updated) }
    }
}
$store
