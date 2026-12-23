# Checkpoint J acceptance report

**Scope** — P130–P149, Automated Testing & Quality Assurance. Reviewed on 22 December 2026 (UTC−05:00), starting from [the I+ publication](https://github.com/19nAm11/RetailFlow/commit/cb43ac8791f768547d7b2a93b9eca2c00e1891d8) plus the working changes submitted with this report.

**Decision** — Local QA checks passed for this publication candidate. Production release acceptance remains open. The [earlier audit](final-test-evidence.md) and [machine-readable evidence](test-evidence/final/audit.json) preserve the first verification, including corrected test failures. The results below are from a separate publication run.

## Requirements and evidence

| Task | Implemented verification | Boundary |
| --- | --- | --- |
| P130 | [Strategy](testing-strategy.md) maps business rules to test types and files | Includes proposed drills. Only executed assertions count here. |
| P131 | xUnit [builders](../tests/Shared/RetailFixture.cs), prices, quantities, transitions and expiration | Domain rules run without a database. |
| P132 | [PostgreSQL fixture](../tests/RetailFlow.IntegrationTests/PostgreSqlTestDatabase.cs) and [API factory](../tests/RetailFlow.IntegrationTests/PostgreSqlApiFactory.cs) | Disposable Testcontainers, per-case databases, migrations and real constraints |
| P133 | [API matrix](api-integration-matrix.md), successful and malformed requests, DTOs, headers, cursors and ProblemDetails | 44 production method/path pairs including four health routes. Schema samples do not cover every combination. |
| P134 | [14 identities](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.PermissionMatrix.cs) with missing or invalid tokens, inactive accounts, MFA and cross-store checks | Active grant checks verified. Provider-side credential revocation remains open. |
| P135 | [Stock invariants](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.StockInvariants.cs), audit ledger, failed writes and rollback | Direct database assertions on balances and movements |
| P136 | [Single-product contention](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.CheckpointFAcceptance.cs) | See repeat results below. |
| P137 | [Overlapping carts](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.OverlappingCarts.cs) with reversed lines and multiple stores | Seeded schedules and reconciliation, [earlier diagnostics](test-evidence/overlapping-carts.json) |
| P138 | [Idempotency matrix](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.OrderIdempotency.cs), missing key, retries, [lost HTTP replies](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.OrderDisconnect.cs) and process termination | One order and reservation effect. Ambiguous manual corrections still require reconciliation. |
| P139 | [Terminal races](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.OrderTerminalRaces.cs) | Confirm/cancel, each against expiry, duplicate confirmations and duplicate cancellations. Twelve schedules per pair. |
| P140–141 | [Real RabbitMQ](messaging-reliability.md), redelivery, deduplication, dead letters, [process and database faults](fault-injection.md) | Small-batch outage and dispatcher recovery. Manual scenarios remain below. |
| P142 | [Coverlet](dotnet-coverage.md) merge by source location, assembly floors and business gaps | Generated files and migrations excluded. SQL and frontend coverage have different scopes. |
| P143–144 | [Two Playwright suites](../frontend/README.md#isolated-playwright-tests) | Chromium with simulated failures plus isolated PKCE/MFA, receiving, cart retries, confirmation, cancellation, shortage, viewer denial and sales |
| P145–146 | [k6](k6-baseline.md) smoke, fixed rate, load, stress and soak profiles | Repeated smoke and mixed only. Earlier stress and three-minute soak have separate evidence. |
| P147 | [PostgreSQL plans](postgresql-load-analysis.md) and [resolver test](../tests/RetailFlow.IntegrationTests/ApplicationAccessPersistenceTests.cs) | An account-only check avoids unnecessary store joins. No end-to-end speedup established. Pending and disabled accounts remain denied. |
| P148 | [CI gates](quality-gates.md) for dependency checks, secrets, builds, test results and coverage | Both mandatory jobs must pass. Weekly and manual k6 jobs are separate. |
| P149 | [Final test audit](final-test-evidence.md) | Includes known gaps, observed failures, fixes and reproducible commands. |

## Publication verification

Windows 10.0.26300, AMD Ryzen 7 H 255 (8 cores, 16 logical processors), 31.27 GiB RAM. Docker Desktop Linux engine 29.10.1 with 16 logical CPUs and 15.26 GiB shared memory. PowerShell 7.6.9, .NET SDK 10.0.404, Node 24.20.0 and npm 11.19.0. No external test database or broker overrides.

| Suite | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: |
| xUnit unit | 142 | 0 | 0 |
| xUnit integration | 549 | 0 | 0 |
| Vitest | 143 | 0 | 0 |
| Node utilities | 10 | 0 | 0 |
| Playwright public and simulated identity | 86 | 0 | 0 |
| Playwright isolated stack | 6 | 0 | 0 |
| **Total** | **936** | **0** | **0** |

The Release build had zero warnings or errors. All seven .NET coverage checks passed. Combined hits were 4,586/4,849 lines (94.57%) and 2,163/2,566 branches (84.29%) using Coverlet’s displayed percentages. The Worker had the lowest branch coverage at 351/565. Coverage is recorded per run because timing-sensitive branches can differ. Backend report directory ID `fc14ef0b63e74b40954bad3b8d8410f2`.

NuGet high/critical audit, project boundaries, PowerShell guard tests, formatting, actionlint 1.7.12, TypeScript, ESLint, production build and preview passed. npm reported zero vulnerabilities. Both browser reports showed zero flaky cases. The table counts test cases once, excluding the separate guard scripts and k6 requests.

```powershell
dotnet restore RetailFlow.slnx --locked-mode -p:NuGetAudit=true -p:NuGetAuditMode=all -p:NuGetAuditLevel=high -warnaserror:NU1900,NU1903,NU1904,NU1905
dotnet format whitespace RetailFlow.slnx --no-restore --verify-no-changes
dotnet build RetailFlow.slnx -c Release --no-restore
./scripts/test.ps1 -Coverage
./tests/ci/quality-gates.tests.ps1
node --test --test-reporter=tap tests/load/workload.test.mjs tests/ci/frontend-gates.test.mjs
Set-Location frontend
$env:CI='true'
npm.cmd ci
npm.cmd run build
npm.cmd audit --audit-level=high --include=dev
npm.cmd run lint
npm.cmd run format:check
npm.cmd run test:preview
npm.cmd test -- --reporter=default --reporter=json --outputFile.json=test-results/vitest.json
node ../scripts/check-frontend-tests.mjs vitest test-results/vitest.json
$env:PLAYWRIGHT_JSON_OUTPUT_FILE='test-results/browser.json'
npm.cmd run test:e2e -- --reporter=dot,json
node ../scripts/check-frontend-tests.mjs browser test-results/browser.json
$env:PLAYWRIGHT_JSON_OUTPUT_FILE='test-results/stack.json'
npm.cmd run test:e2e:stack -- --reporter=dot,json
node ../scripts/check-frontend-tests.mjs stack test-results/stack.json
Set-Location ..
```

## PostgreSQL contention

Run `47a1a877-d85d-452d-bc3e-ddf4394b9045` repeated the 100-unit test three times on fresh databases. A shared start signal released 500 TestServer requests with distinct idempotency keys, each for one unit. A second barrier checked overlapping SQL writes. The connection pool limit was 32. There was no closure or expiry traffic.

| Trial | HTTP 201 | HTTP 409 insufficient stock | Unexpected | On hand | Reserved | Available | Oversold |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 100 | 400 | 0 | 100 | 100 | 0 | 0 |
| 2 | 100 | 400 | 0 | 100 | 100 | 0 | 0 |
| 3 | 100 | 400 | 0 | 100 | 100 | 0 | 0 |

The test queried PostgreSQL directly before cleanup. Each trial matched all 100 orders with committed responses and recorded 100 reservations, movements, outbox rows and keys, zero duplicate keys, zero invalid balances and peak reserved of 100. See [earlier trial reports](test-evidence/order-concurrency.json) for the report format.

Multi-store carts also reconciled. Seed 1701 had 18 creations and 78 shortages. Seed 4103 had 19 and 77. Both had zero unexpected responses, deadlocks, retries or timeouts. The seed fixes the input, while scheduling determines which carts win.

## Loopback performance

Each profile used a fresh PostgreSQL 19.0 database with 10 stores, 1,000 products, 10,000 balances and 10,000 historical orders. A disposable Keycloak 26.8.2 identity exercised one local Release API replica over HTTP. The Windows k6 v1.6.1 process shared the workstation with the API. No Worker, RabbitMQ, Redis or external ingress participated.

| Profile | Requests | Req/s | Client p50 / p95 / p99 (ms) | Expected shortages | Unexpected errors | Error rate | Dropped |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| smoke | 62 | 4.03 | 6.50 / 61.40 / 341.30 | 2 | 0 | 0.00% | 0 |
| mixed | 1200 | 20.00 | 5.00 / 21.00 / 25.01 | 0 | 0 | 0.00% | 0 |

Both profiles passed their thresholds and PostgreSQL reconciliation. Unexpected conflicts were zero. The mixed row excludes 15 warm-up orders. The [publication measurements](test-evidence/final/publication.json) include the final database totals after warm-up and all 180 measured creates. Smoke started cold. The two profiles differ in schedule and sample size, so their percentiles should not be used to estimate an improvement. Local run IDs were `ab78cfa44b8d45589cf2a7b6f999217e` and `a715b94e511d470ab897aac803e3f361`. The [k6 guide](k6-baseline.md) links earlier benchmark artifacts.

```powershell
$tool='./TestResults/k6/tool/k6-v1.6.1-windows-amd64/k6.exe'
./scripts/k6.ps1 -Profile smoke -K6 $tool
./scripts/k6.ps1 -Profile mixed -K6 $tool
```

## Remaining release work

- Verify invalidation of still-valid provider credentials, invitation delivery, provider recovery and privileged administration in a hosted environment.
- Run the 120-second broker interruption with 100 events and timed recovery, consumer termination around commit, interrupted replay and restore drills. Consumer deduplication permits redelivery.
- Exercise mixed receipts, corrections, reservations and closures in one ledger. Expand browser and assistive-technology coverage.
- Run sustained soak and the deployed HTTPS PERF-01 workload with the Worker active. Verify ingress, observability, migration promotion, networking and production configuration separately.
