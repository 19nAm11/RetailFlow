#!/usr/bin/env bash
# Ubuntu x64 GitHub runners. Do not print matches or save raw reports.
set -euo pipefail
cd "$(dirname "$0")/.."
: "${RUNNER_TEMP:?Missing runner temporary directory}"
curl --fail --silent --show-error --location --proto '=https' \
https://github.com/gitleaks/gitleaks/releases/download/v8.30.1/gitleaks_8.30.1_linux_x64.tar.gz -o "$RUNNER_TEMP/gitleaks.tar.gz"
echo "551f6fc83ea457d62a0d98237cbad105af8d557003051f41f3e7ca7b3f2470eb  $RUNNER_TEMP/gitleaks.tar.gz" | sha256sum --check
tar -xzf "$RUNNER_TEMP/gitleaks.tar.gz" -C "$RUNNER_TEMP" gitleaks
scan() {
  "$RUNNER_TEMP/gitleaks" "$@" --config .gitleaks.toml --redact=100 --no-banner
}
case "$1" in
  repository)
    test "$(git rev-parse --is-shallow-repository)" = false
    bash scripts/scan-secret-candidate.sh "$RUNNER_TEMP/gitleaks"
    bash tests/ci/secret-scan.tests.sh "$RUNNER_TEMP/gitleaks"
    scan git . --log-opts="--all --diff-merges=first-parent"
    ;;
  frontend)
    test -s frontend/dist/index.html
    scan dir frontend/dist
    ;;
  *) exit 2 ;;
esac
