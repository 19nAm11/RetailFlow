# Pull request quality gates

## Merge policy

Require **PR quality gate** from GitHub Actions in the ruleset for `main`. The [CI workflow](../.github/workflows/ci.yml) defines the check. Enabling it in repository settings is a separate maintainer action. Verify it appears on a PR before replacing an existing required check. Keep the existing job names **Build and test** and **Frontend and isolated browser tests** if they are already required.

CI runs on pull requests, merge groups, weekly schedules and manual dispatch on Ubuntu 24.04. There are no path exclusions, draft exemptions, shared database credentials or secret-dependent suites. The three jobs run independently. The final job uses `always()` and accepts only three successful job results. A skipped, cancelled, timed-out or failed job cannot produce a passing gate. If the workflow never starts, treat the missing required status as pending. Never use an administrative bypass to resolve a missing check.

A failed prerequisite stops later commands in its job. Inspect the first failure and rerun the complete workflow on the corrected revision. Artifact uploads can still run after failure. They cannot turn a failure into success. Review changes to workflows, thresholds, test selection, package sources and lockfiles as part of the PR.

## What runs when

| Frequency | Required work | Evidence and failure conditions |
| --- | --- | --- |
| Every PR and merge group | [Supply chain checks](dependency-security.md) including the standalone benchmark lock, exact npm and image pins, action SHA and advisory checks, constrained runtime smoke tests and Trivy | Fail on scan errors, unsupported detected operating systems, high or critical Actions or final runtime findings. Review base and development image warnings in `image-findings`. |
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

Also run the [dependency and container checks](dependency-security.md#repeat-the-checks) from the repository root. On Linux include `--with-deps` in the Chromium install as CI does. Inspect `retailflow-test-results` for TRX, Cobertura, business gaps, coverage summaries and concurrency JSON. The local equivalents are under `TestResults/ci/<run-id>` and `TestResults/order-concurrency/`. Browser reports stay in ignored `frontend/test-results/`. A failure before report creation requires the step log. Never treat an absent report as proof of success.
