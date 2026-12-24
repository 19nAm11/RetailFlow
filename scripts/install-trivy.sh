#!/usr/bin/env bash
# GitHub-hosted Ubuntu x64 runner
set -euo pipefail
: "${RUNNER_TEMP:?Missing runner temporary directory}"
cd "$RUNNER_TEMP"
curl --fail --silent --show-error --location --proto '=https' \
  https://github.com/aquasecurity/trivy/releases/download/v0.77.0/trivy_0.77.0_Linux-64bit.tar.gz -o trivy.tar.gz
echo 'c9504e6ff8184b91e8e7266c84ad8538f76347f1e5488e07cb083855883cd9a6  trivy.tar.gz' | sha256sum --check
tar -xzf trivy.tar.gz trivy
./trivy --version
