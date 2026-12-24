#!/usr/bin/env bash
# Exercise failure and success using a harmless, test-specific scanner rule.
set -euo pipefail
scanner="$1"
root="$(git rev-parse --show-toplevel)"
: "${RUNNER_TEMP:?Missing temporary directory}"
fixture="$(mktemp -d "$RUNNER_TEMP/retailflow-scan-test.XXXXXX")"
output="$(mktemp "$RUNNER_TEMP/retailflow-scan-test-output.XXXXXX")"
trap 'rm -rf -- "$fixture"; rm -f -- "$output"' EXIT
cd "$fixture"
git init -q
cat > .gitleaks.toml <<'EOF'
[[rules]]
id = "synthetic-canary"
description = "Scanner regression marker"
regex = '''RF_SCAN_TEST_CANARY_[A-Z0-9]{16}'''
EOF
marker='RF_SCAN_TEST_CANARY_SYNTHETIC1234567'

check_failure() {
  if bash "$root/scripts/scan-secret-candidate.sh" "$scanner" > "$output" 2>&1; then
    printf 'Expected secret candidate scan to fail.\n' >&2
    exit 1
  fi
  if ! grep -Eq 'leaks found: [1-9][0-9]*' "$output"; then
    printf 'Expected synthetic canary detection.\n' >&2
    exit 1
  fi
  if grep -Fq -- "$marker" "$output"; then
    printf 'Scanner printed an unredacted canary.\n' >&2
    exit 1
  fi
}

printf '%s\n' "$marker" > source.cs
check_failure
rm -f -- source.cs
printf '%s\n' "$marker" | gzip -c > evidence.ndjson.gz
check_failure
rm -f -- evidence.ndjson.gz

printf 'not a gzip stream\n' > broken.gz
if bash "$root/scripts/scan-secret-candidate.sh" "$scanner" > "$output" 2>&1; then
  printf 'Expected corrupted gzip evidence to fail scanning.\n' >&2
  exit 1
fi
rm -f -- broken.gz
printf 'clean fixture\n' > source.cs
bash "$root/scripts/scan-secret-candidate.sh" "$scanner"

cat > scanner-error.sh <<'EOF'
#!/usr/bin/env bash
printf 'ERR error=synthetic-read-error\n' >&2
exit 0
EOF
chmod +x scanner-error.sh
if bash "$root/scripts/scan-secret-candidate.sh" "$fixture/scanner-error.sh" > "$output" 2>&1; then
  printf 'Expected scanner read errors to fail despite the scanner exit code.\n' >&2
  exit 1
fi
grep -q 'Candidate scan reported an incomplete read' "$output"
printf 'Secret scanner source, gzip, corruption, read-error and clean-fixture checks passed.\n'
