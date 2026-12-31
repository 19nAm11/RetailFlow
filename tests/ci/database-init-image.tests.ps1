#requires -Version 7.3
param([string]$Image = 'retailflow-db-init:candidate')

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$config = docker image inspect --format '{{json .}}' $Image | ConvertFrom-Json
if ($config.Os -cne 'linux' -or $config.Architecture -cne 'amd64' -or $config.Config.User -cne '70:70' -or
    ($config.Config.Entrypoint -join ' ') -cne '/bin/sh /database-init/entrypoint.sh') {
    throw 'Expected the Linux amd64 initializer entrypoint with UID/GID 70:70.'
}

$run = @('--pull=never', '--rm', '--network', 'none', '--read-only', '--cap-drop=ALL', '--security-opt=no-new-privileges:true')
$probe = @'
test "$(id -u):$(id -g)" = 70:70
psql --version | grep -F 'psql (PostgreSQL) 18.'
libraries="$(ldd "$(command -v psql)")"
printf '%s\n' "$libraries" | grep -F libgssapi_krb5.so.2
printf '%s\n' "$libraries" | grep -F libssl.so.3
test -s /etc/ssl/certs/ca-certificates.crt
grep -F 'PGSSLMODE=verify-full PGSSLROOTCERT=system PGGSSENCMODE=disable' /database-init/entrypoint.sh

installed="$(apk --no-network list --installed krb5-libs | sed -n 's/^krb5-libs-\([^ ]*\) .*/\1/p')"
test -n "$installed"
case "$(apk version -t "$installed" 1.22.5-r0)" in
  '='|'>') printf 'krb5-libs %s\n' "$installed" ;;
  *) echo 'krb5-libs must fix CVE-2026-155441 (1.22.5-r0 or newer).' >&2; exit 1 ;;
esac
if apk --no-network info -e krb5-server >/dev/null 2>&1 || command -v kadmind >/dev/null 2>&1; then
  echo 'The initializer includes an unused Kerberos administration server.' >&2
  exit 1
fi
kadmind_files="$(find /bin /sbin /usr /database-init -name kadmind -print)"
test -z "$kadmind_files"
'@
docker run @run --entrypoint /bin/sh $Image -ec ($probe.Replace("`r`n", "`n"))

# Start without a credential on an isolated network. It must stop before invoking psql.
$previousExitCode = $LASTEXITCODE
$output = & {
    $PSNativeCommandUseErrorActionPreference = $false
    docker run @run $Image 2>&1 | Out-String
}
$startupExitCode = $LASTEXITCODE
if ($startupExitCode -ne 2 -or $output.Trim() -cne 'Missing database initialization credential.') {
    throw "Expected the missing-credential rejection with exit code 2. Docker returned exit code $startupExitCode."
}
# The Actions pwsh wrapper forwards LASTEXITCODE. Restore it only after validating the expected failure.
$global:LASTEXITCODE = $previousExitCode
'Verified PostgreSQL client and TLS dependencies, fixed Kerberos libraries, absent kadmind, and guarded startup.'
