# Pull request quality gates

## Merge policy

The active **RetailFlow required CI** ruleset for `main` in `19nAm11/RetailFlow` requires the GitHub Actions **PR quality gate** check with no bypass actors. The [CI workflow](../.github/workflows/ci.yml) defines the check. For another repository, require this check in its branch rules and verify it appears on a PR before replacing an existing required check. Keep the existing job names **Build and test** and **Frontend and isolated browser tests** if they are already required there.

CI runs on pull requests, merge groups, weekly schedules and manual dispatch on Ubuntu 24.04. There are no path exclusions, draft exemptions, shared database credentials or secret-dependent suites. The final job uses `always()` and accepts only four successful prerequisite results. A skipped, cancelled, timed-out or failed prerequisite cannot produce a passing gate. If the workflow never starts, treat the missing required status as pending. Never use an administrative bypass to resolve a missing check. [GitHub Actions job dependencies](https://docs.github.com/en/actions/reference/workflows-and-actions/workflow-syntax#jobsjob_idneeds)

A failed prerequisite stops later commands in its job. Inspect the first failure and rerun the complete workflow on the corrected revision. Artifact uploads can still run after failure. They cannot turn a failure into success. Review changes to workflows, thresholds, test selection, package sources and lockfiles as part of the PR.

## What runs in parallel

| Job | Work and ordering within the job |
| --- | --- |
| Repository and infrastructure policy | Secret scanning, workflow permission checks, Compose network policy, compiled Azure infrastructure, four synthetic parameter sets, immutable federation scope, recovery evidence and budget assertions, simulated deployments and failure tests for test and coverage reports. The job verifies the Bicep compiler checksum before execution and requires no Azure credentials. |
| Build and test | Locked NuGet audit, whitespace check, Release build, and structured logging checks. Then verify Linux Docker and run unit tests before the full PostgreSQL and RabbitMQ integration suite. Keep these two suites sequential on the same build because Coverlet merges the unit hits into the integration run. |
| Frontend and isolated browser tests | Locked npm install and dependency audit, lint, format, types and preview, followed by Vitest and browser tests. The Azure artifact tests use the SWA HTTPS emulator. The JSON gate requires all eight named Azure journeys to pass on their first attempt. The summary includes only counters. Real browser-stack journeys build their own backend in an isolated output directory. |
| Dependency pins and runtime image audit | Dependency and registry policy regressions, container builds, constrained API and Worker startup, Worker shutdown against disposable dependencies, the [release migration rehearsal](database-migration-deployment.md), and Trivy. The same candidate image IDs are scanned after the smoke tests. |
| PR quality gate | Waits for the four independent jobs above and fails unless every result is `success`. Configure this stable check name as required in the `main` branch ruleset. |

There is no shared PostgreSQL workflow service. The integration suite owns a disposable PostgreSQL container and creates an isolated database for each test case. RabbitMQ and the real-browser stack also own their fixtures. Keep a functioning Linux Docker daemon, image pull access, and the Testcontainers resource reaper enabled. Clear all `RETAILFLOW_TEST_POSTGRES`, `RETAILFLOW_TEST_RABBITMQ`, and `RETAILFLOW_TEST_RABBITMQ_CTL` overrides before a full run. The broker-outage and recovery cases need permission to stop and restart their own containers.

## What runs when

| Frequency | Required work | Evidence and failure conditions |
| --- | --- | --- |
| Every PR and merge group | [Supply chain checks](dependency-security.md) including the standalone benchmark lock, exact npm and image pins, action SHA and advisory checks, constrained runtime smoke tests, Worker shutdown and Trivy | Fail on scan errors, unsupported detected operating systems, high or critical Actions or final runtime findings. Review base and development image warnings in `image-findings`. |
| Every PR and merge group | Gitleaks candidate scan, locked .NET restore with transitive NuGet audit and project boundary checks, whitespace verification across the solution and Release compilation with the SDK in `global.json` | Lock drift, build or formatting errors, high or critical vulnerabilities and audit failures block the job. NU1900 and NU1905 are errors alongside NU1903 and NU1904. |
| Every PR and merge group | All xUnit unit and integration tests, including API contracts, store permissions, migrations, real PostgreSQL, RabbitMQ, inventory, orders, analytics and idempotency | Both TRX reports must have cases from the intended assembly and equal totals for definitions, results, executed and passed tests. All outcomes must be Passed. Coverage floors below also apply. |
| Every PR and merge group | [Infrastructure privilege and network checks](infrastructure-access.md) | Required restricted-account and schema ownership integration cases, distinct workload secret references, verification-only workflow roles and loopback Compose network checks. |
| Every PR and merge group | Expensive correctness checks including three 500-request races for 100 units, overlapping carts, closure races, broker outage, redelivery, API and dispatcher termination | Included in the full integration suite. [TRX checks](../scripts/quality-gates.ps1) also require all 14 permission matrix identities, the 500-request race, broker outage, API exits both before and after commit, and the dispatcher exit by exact case name. No load generator targets a shared service. |
| Every PR and merge group | Node 24, `npm ci --include=dev`, npm audit, ESLint, Prettier, TypeScript, Vite production build and preview HTTP verification | Lock mismatches, audit errors, high or critical advisories including dev dependencies, warnings from ESLint, formatting drift, type errors, build or preview failures block the job. |
| Every PR and merge group | Vitest, Node workload contract tests and gate regression tests | Require passing tests in every `frontend/src/**/*.test.{ts,tsx}` file and a successful Node TAP run with no skips or TODOs. Node exercises k6 workload logic without starting any VUs. |
| Every PR and merge group | Selected Chromium projects for public content, app shell, accessibility, anonymous demo, simulated OIDC and API failures | Require the five browser spec files and the matching Chromium projects. |
| Every PR and merge group | Six real-stack journeys against disposable Keycloak, Kestrel and PostgreSQL | MFA product creation with receipt and correction history, confirmed sale and analytics, cancellation, insufficient stock, Associate checkout with a lost response and denied viewer write. The [report checker](../scripts/check-frontend-tests.mjs) requires each journey by file and title. Both Playwright runs reject missing reports, skips, expected failures, retries and flaky outcomes. |
| Mondays at 04:23 UTC | [Isolated performance tests](../.github/workflows/performance.yml) on the default branch, k6 `mixed` profile | A separate job checks workload thresholds, exact request delivery and PostgreSQL reconciliation. Its failures are visible separately from PR checks. Inspect the first failing run before comparing runner latency. |
| Manual dispatch | Same isolated workflow with `smoke`, `mixed`, `load`, `stress`, `soak` (30 minutes) or `perf01` (10 minutes) | Run before release or to investigate a performance-sensitive change. See [profiles and thresholds](k6-baseline.md). Use [local database diagnostics](postgresql-load-analysis.md) for plans and contention. |
| Manual release verification | Hosted identity, email delivery, real deployment capacity and operator-only [fault procedures](fault-injection.md) | Require a separately authorized isolated target. A local or hosted-runner pass cannot certify these environments. |

CI scans the fresh candidate tree and fetched Git history before restore with checksum-pinned Gitleaks 8.30.1, redacted output and [default rules with a narrow exception](../.gitleaks.toml) for three exact source hashes. The [candidate scanner](../scripts/scan-secret-candidate.sh) checks plain files and compressed evidence separately and fails on incomplete reads. [Scanner regression tests](../tests/ci/secret-scan.tests.sh) check source and gzip detection, redaction, corrupt input, read errors and clean results. A separate scan checks compiled frontend assets after the production build. [Secret configuration tests](../tests/ci/secret-settings.tests.ps1) check templates and cloud references. [Dependency checks](../scripts/quality-gates.ps1) inspect the restored .NET 10 assets for every production project. Review any external package added to Domain and any dependency pointing back to a host.

When renaming a required case, update the corresponding report checker and [gate tests](../tests/ci/) in the same PR. A filtered local run is useful for debugging. Only full runs count for acceptance.

The scheduled job verifies the pinned Linux k6 archive by SHA-256. The runner only accepts local Docker, starts a fresh disposable stack and generates a short-lived identity. It accepts a profile name and no target URL. Its `isolated-k6-<attempt>` artifact retains JSON and compressed samples for 14 days. Avoid publishing browser traces or authenticated request dumps. Review lower-severity advisories separately and update affected lockfiles deliberately.

## Coverage policy

These minimum percentages use the [measured Release baseline](dotnet-coverage.md). Each assembly must meet **both** floors independently. The [summary script](../scripts/coverage-summary.ps1) cross-checks Coverlet JSON against Cobertura, validates the merge and writes the summary before testing exact ratios. Missing or duplicate assemblies and zero denominators fail. A high aggregate percentage cannot compensate for an uncovered layer.

| Assembly | Unit lines / branches | Combined lines / branches |
| --- | ---: | ---: |
| Domain | 90% / 90% | 95% / 90% |
| Application | 55% / 60% | 95% / 90% |
| API | Combined only | 90% / 85% |
| Infrastructure | Combined only | 90% / 80% |
| Worker | Combined only | 70% / 55% |

The Domain rules are directly testable. Application use cases also run through integration tests, so their combined floor is higher. Worker process termination can lose in-memory coverage hits. Retain the recovery assertions even when those paths are hard to measure. Frontend checks require executed component and browser scenarios. No frontend percentage is claimed. Add tests for changed decisions and review uncovered branches before changing a floor. Generated code, migrations and automatic properties follow the [existing exclusions](../tests/Directory.Build.targets).

## Reproduce and diagnose

Use PowerShell 7 from the repository root, Linux containers, Node 24 and the pinned SDK. Clear external test service overrides. Use a clean checkout and keep ports 4174–4176 available. Run the commands in order and stop at any failure. The Playwright stack builds into `TestResults/playwright-host` so it cannot overwrite binaries instrumented by Coverlet.

```powershell
dotnet restore RetailFlow.slnx --locked-mode -p:NuGetAudit=true -p:NuGetAuditMode=all -p:NuGetAuditLevel=low -warnaserror:NU1900,NU1903,NU1904,NU1905
dotnet format whitespace RetailFlow.slnx --no-restore --verify-no-changes
dotnet build RetailFlow.slnx -c Release --no-restore
./tests/ci/quality-gates.tests.ps1
./scripts/test.ps1 -Coverage
node --test tests/load/workload.test.mjs tests/ci/frontend-gates.test.mjs

Set-Location frontend
$env:CI = 'true'
npm ci --include=dev
npm audit --include=dev --audit-level=high
npm run lint
npm run format:check
npm run build
npm run test:preview
npm test -- --reporter=default --reporter=json --outputFile.json=test-results/vitest.json
node ../scripts/check-frontend-tests.mjs vitest test-results/vitest.json
npm exec -- playwright install chromium --only-shell
$env:PLAYWRIGHT_JSON_OUTPUT_FILE = 'test-results/browser.json'
npm run test:e2e -- --reporter=dot,json
node ../scripts/check-frontend-tests.mjs browser test-results/browser.json
$env:PLAYWRIGHT_JSON_OUTPUT_FILE = 'test-results/stack.json'
npm run test:e2e:stack -- --reporter=dot,json
node ../scripts/check-frontend-tests.mjs stack test-results/stack.json
```

Also run the [dependency and container checks](dependency-security.md#repeat-the-checks) from the repository root. On Linux include `--with-deps` in the Chromium install as CI does.

### Debug a failed run

1. Open the first failed prerequisite job under **Actions → CI**. The final gate only summarizes prerequisite results. From GitHub CLI, use `gh run view <run-id> --log-failed`. Compare the run SHA to the candidate before rerunning. [GitHub workflow logs](https://docs.github.com/en/actions/how-tos/monitor-workflows/use-workflow-run-logs)
2. For dependency failures, identify the lockfile, package/advisory or image pin and reproduce the exact locked restore, audit or image-policy command. Registry or advisory-source outages fail closed. Rerun after restoring access. Avoid changing the lockfiles or audit threshold solely to retry a network failure.
3. For Testcontainers startup failures, check `docker version`, verify the server reports `linux`, and confirm the pinned images can be pulled. Inspect daemon access, disk capacity, and resource-reaper startup. For an assertion failure, use the failing TRX case name as a `dotnet test --filter` while diagnosing. Rerun the full coverage gate to validate the fix.
4. Download `retailflow-test-results` for TRX, Cobertura, business gaps, coverage summaries and concurrency JSON. Local equivalents are in `TestResults/ci/<run-id>` and `TestResults/order-concurrency/`. `image-findings` holds the sanitized Trivy summary. `retailflow-frontend-summary` contains only fixed counters and report availability, even if a frontend test fails after producing a report. Raw browser JSON, attachments and traces stay in ignored `frontend/test-results/`. Use the matching step log when a report was never produced. These artifacts have 14-day retention. [GitHub workflow artifacts](https://docs.github.com/en/actions/concepts/workflows-and-actions/workflow-artifacts)

## P181 verification

The locked NuGet audit, .NET whitespace check and Release build passed locally. The full coverage run passed 142 unit tests and 622 integration tests with zero skips, and every coverage floor passed. Frontend npm audit, lint, format, build, 156 Vitest tests, 86 Chromium tests, and six real-stack browser tests passed. The new artifact summary was checked against all three real frontend reports and a synthetic failure containing private fields. The network policy and Worker shutdown checks passed. Local checks also confirmed that each required job's failure, cancellation or skip fails the final gate. The GitHub ruleset is active. The updated workflow has yet to run on hosted Actions.
