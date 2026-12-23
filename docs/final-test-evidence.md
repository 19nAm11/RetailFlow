# RetailFlow final test evidence

**Audit date** — 22 December 2026, local Windows workstation (UTC−05:00).

**Scope** — [v1.0 requirements](requirements.md), [acceptance criteria](requirements.md#release-acceptance-criteria), [user stories](user-stories.md), [business rules](business-rules.md), [non-functional targets](non-functional-requirements.md) and [testing strategy](testing-strategy.md).

**Decision** — Local verification only. **Release acceptance remains open.** In particular, the two-minute broker drill, deployed HTTPS baseline, Azure and hosted identity checks are outstanding.

Revision `cb43ac8791f768547d7b2a93b9eca2c00e1891d8` on main with existing uncommitted work and the audit changes. Checking out that SHA alone does not reproduce these results. This was a local working-tree run, without a push or a hosted CI result. The [sanitized evidence](test-evidence/final/audit.json) includes run times, source fingerprints, suite totals, per-assembly coverage, concurrency results and expiry observations. Raw TRX and browser reports stay in ignored test output directories.

## Environment

Windows 10.0.26300, AMD Ryzen 7 H 255, 8 cores / 16 logical processors, 33,580,437,504 bytes of physical memory. Docker Engine 29.10.1 ran Linux containers with 16 CPUs and 16,384,913,408 bytes shared. PowerShell 7.6.9, .NET SDK 10.0.404, Node 24.20.0, npm 11.19.0, Vitest 4.1.12 and Playwright 1.66.0 with Chromium headless shell. The real-stack tests used local Kestrel, Vite and isolated TLS Keycloak 26.8.2. PostgreSQL 19.0, RabbitMQ 4.4.1 and Redis 8.12.0 ran through disposable Testcontainers. External service overrides were unset. No production accounts or external load targets were used.

## Results from the final local run

| Check | Observed | Outcome |
| --- | --- | --- |
| Locked restore, NuGet audit, formatting, .NET Release build | Build completed with 0 warnings and 0 errors after the formatting fix | Pass |
| Unit / integration | 142 / 549 passed, 0 failed, 0 skipped. Integration ran 18:29:48–18:40:30 local time | Pass |
| Merged Coverlet | 4,588/4,849 lines (94.61%), 2,166/2,566 branches (84.41%). All seven scope/assembly combinations met both thresholds | Pass |
| Frontend dependencies, lint, formatting, TypeScript, production build and preview | npm reported 0 vulnerabilities. Preview checked public pages, private route indexing and 404s | Pass |
| Vitest / Node workload and gate tests | 143 component and unit cases across 14 files, 10 Node cases. No skips | Pass |
| Playwright | 86 browser cases and 6 live-stack journeys. No skipped, unexpected or flaky results in either full report | Pass |
| Separate repeatability checks | Two changed stack tests and all six new .NET cases passed again on fresh fixtures | Pass |
| PowerShell gate regressions, dependency graphs, actionlint 1.7.12 and Git whitespace | All passed. GitHub-hosted execution was outside this run | Pass |

**Inventory contention.** All three trials with 500 distinct keys returned 100 successes and 400 shortages against 100 units each, with no overselling or unexpected results. The smaller 20-request race reserved exactly ten. Multi-store seeds 1701 and 4103 each completed 96 attempts with 19 creates and 77 shortages. Both reconciled with zero deadlocks, retries, client or database timeouts.

**Expiry.** A real hosted expiry service used default 50-order pages and a five-second poll. The fixture seeded 100 two-line orders with one common PostgreSQL UTC deadline. Every 250 ms the observer checked expired status, two movements per order and the remaining holds against pending quantities in a single snapshot. The next PostgreSQL clock read provides an upper bound for first visibility. The final checks cover all 200 released reservations, unchanged on-hand quantities and 100 distinct expiry events. The last release was observed **11.615497 seconds** after expiry under coverage and **12.444477 seconds** on the uninstrumented repeat. A separate test uses a controlled clock to cross a deadline while stopped, rejects both late actions and starts two replacement hosts. It checks one terminal audit change and one logical event. OS supervisor behavior was outside this test.

**Coverage priorities.** Worker branch coverage was the lowest at 61.94% (350/565). Prioritize interrupted replay, retry metadata and maintenance entry points. Remaining business misses cluster in `InventoryMovement` and `InventoryBalance`. Review each missed code location against the business assertions. No percentage is inferred for SQL or the frontend.

## Requirement audit

“Pass” below means the identified local assertions ran successfully. “Partial” marks a requirement with additional unverified behavior. The [strategy](testing-strategy.md#business-traceability) maps individual tests to rules. The [API matrix](api-integration-matrix.md) details methods, routes and response expectations.

| Criteria | Result | Evidence and limits |
| --- | --- | --- |
| AC-01 · FR-01, FR-10 · US-01–02 · SEC-01 | Pass locally | [Permission matrix](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.PermissionMatrix.cs) exercises all 14 identities. Administration contracts and same-token membership tests verify grants, revocation, audit identity and disabled users. A known store outside scope returns 403. Hidden order IDs can return 404. Provider token revocation is a separate gap. |
| AC-02 · FR-02–03 · US-03–06 · COR-01 | Pass locally | Inventory persistence and stock-audit tests check database constraints, last-unit holds and correction boundaries. The [real catalog journey](../frontend/e2e/stack/catalog.stack.ts) now receives 15, corrects −2, checks 13 available, then verifies both history rows, timestamp, actor and reason. |
| AC-03 · FR-04, FR-08 · US-07 · COR-01–02 | Pass locally | Two-line failures, intermediate rollback, cart permutations, simultaneous corrections, 20-for-10 and repeated 500-for-100 races. The [cache tests](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.CatalogCache.cs) force an old catalog read across an independent SQL edit. Both live and stopped Redis variants require an $8.50 price snapshot, $30 total, exact exhaustion, another store unchanged, and rejection of a subsequent short or inactive line without any new business effects. |
| AC-04 · FR-05 · COR-03, REL-01 | Pass locally | Ten concurrent equivalent creates, payload/store changes, scope checks, HTTP disconnect and API restart. The new [Associate journey](../frontend/e2e/stack/orders.stack.ts) corrects a real 409, forwards the corrected cart to the API, drops the 201 after commit and requires a 200 replay with the same key and order ID. |
| AC-05 · FR-06–07 · US-08–10 · REL-T01 | Pass in local hosted Worker scope | [Deadline, burst and restart](../tests/RetailFlow.IntegrationTests/OrderExpiryTests.cs), [terminal disconnects](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.OrderDisconnect.cs), closure races and second-line rollback. The burst observes committed reads directly in PostgreSQL. Deployed HTTP visibility and process supervision remain unmeasured. |
| AC-06 · FR-08–09 · REL-02, REL-T02 | Partial | Real broker outage, process exits, rollback, duplicate delivery, dead lettering, settlement and receipt tests. The [broker test](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.BrokerOutage.cs) demonstrates recovery for a small batch. No qualifying 120-second outage with 100 events timed from a successful publish probe was run. |
| AC-07 · FR-10 · US-01, US-05–11 | Pass for selected flows | Six live journeys cover MFA, receiving, corrections, both terminal actions by an Associate, denial, stock conflicts, replay and analytics. The 86 other Chromium cases include simulated API/provider behavior and anonymous pages. The [OpenAPI tests](../tests/RetailFlow.IntegrationTests/HealthAndOpenApiTests.cs) check registry alignment and representative schemas. They cannot establish every schema variant. |
| AC-08 · NFR-01–05 · MNT-01–02, SEC-02, OBS-01, DEP-01–02 | Partial | Builds, dependency boundaries, tests, candidate scan, disposable migrations and health behavior verified locally. No clean production-style Compose boot, deployed trace across processes, Azure ingress, migration promotion, private networking, hosted CI or deployed credential checks. |
| AC-09 · NFR-06 · PERF-01 | Not run | [Local k6 evidence](k6-baseline.md) is historical. No new deployment run with the API and Worker, HTTPS, 9,600 reads and 2,400 creates over ten measured minutes. No deployment latency or capacity claim. |
| NFR-07 | Partial | See AC-05 and AC-06. One service target passing locally cannot establish both. |

## Gaps and failure analysis

- **Endpoints.** No entirely untested production method/path pair was found. [ApiSurface](../tests/RetailFlow.IntegrationTests/ApiSurface.cs) enumerates 44 pairs. Four health routes have dedicated live/ready tests. The remaining 40 cover identity and access (8), stores (4), products (6), inventory (9), orders (7) and analytics (6). Policy and contract execution differ from a live browser run. Invitation delivery, Admin access management, store editing and threshold updates still lack a complete browser journey through the real stack. The local OpenAPI document is tested separately.
- **State transitions.** Reserved → confirmed, cancelled or expired, duplicate terminal actions, opposing actions, waiting on locks, exact-deadline denial, rollback and worker races all have tests. New lost-response tests interrupt loopback HTTP after commit, require same-action recovery and reject the opposite action with 409. A single JSON database snapshot verifies balances, reservations, order history, movements, keys and outbox identities remain unchanged. A combined multi-store ledger mixing adjustments, retries, carts and closures in one concurrent run remains open. So does a browser recovery after an ambiguous stock adjustment.
- **Recovery and security.** Release blockers include provider-side revocation of an unexpired token, the full broker backlog drill and deployment verification. Outstanding destructive drills include abrupt consumer exits on either side of commit, interrupted administrative replay or rebuild, database failover and restore. Use isolated environments and the [fault procedures](fault-injection.md). Never infer exactly-once delivery from consumer deduplication.

## Failures, reliability and fixes

- The initial targeted cache and HTTP disconnect run passed all four cases. The first targeted expiry run passed 13 of 14. The new assertion tried to translate the unmapped `StockReservation.State` property into SQL. The corrected test reads all 200 reservations without tracking and checks their domain states in memory. It also verifies on-hand quantities and the exact set of expired order IDs in the outbox. A separate formatting check rejected the new cache test initializer. Formatting was fixed and checked again. Neither failure was a production defect.
- The initial Vitest run passed but warned about a promise settling outside React `act`. The [retry test](../frontend/src/shared/ui/requestFeedback.test.tsx) now awaits the rejected promise inside the update boundary. The two changed stack scenarios passed on a second run with new identities and databases. A historical startup-test disposal issue was fixed in commit `789f8f6`. No confirmed intermittent failure surfaced in the observed runs. This is limited sampling. Fixed loopback ports, clock skew for OTP, cold image pulls, host CPU and disk contention remain risks. The Playwright host now has separate build outputs so a browser build cannot replace assemblies under Coverlet.
- The first local Gitleaks scan reported eight matches for three SHA-256 source hashes in k6 and PostgreSQL evidence. The [exception](../.gitleaks.toml) applies only to the generic rule, the evidence path, exact filename and exact digest lines. A generated random substitute in the same field was rejected with exit code 42. Only the candidate tree was inspected. No claim is made about Git history or deployed logs. The CI binary is checksum pinned. The [graph check](../scripts/quality-gates.ps1) also rejects an API → Worker dependency or a Domain package. Synthetic negative tests and the five actual restore graphs passed.
- The release team still needs the [timed RabbitMQ drill](testing-strategy.md#p1--mandatory-acceptance-and-operational-readiness), authenticated deployment test and operational security checks. Additional regression work includes retained event-version fixtures and machine comparison of the frontend contract with the generated OpenAPI schemas. Avoid automatic retries that obscure the original failure.

## Commands and evidence locations

Executed from the repository root in PowerShell 7. Commands below group the final checks by suite. The first expiry run left its failure in `TestResults/audit-expiry/Expiry.trx`. The release run used fresh outputs under `TestResults/ci/9334f1cfa7ae43389439526d8c21bebe/`. The additional graph and gate checks were exercised against generated results. The hosted workflows were linted locally.

```powershell
dotnet test tests/RetailFlow.IntegrationTests -c Release --no-restore --filter 'FullyQualifiedName~CheckoutUsesCommittedPrices|FullyQualifiedName~LostTerminalResponse' --logger 'console;verbosity=minimal'
dotnet test tests/RetailFlow.IntegrationTests -c Release --no-restore --filter 'FullyQualifiedName~OrderExpiryTests' --logger 'trx;LogFileName=Expiry.trx' --results-directory TestResults/audit-expiry --logger 'console;verbosity=minimal'
dotnet restore RetailFlow.slnx --locked-mode -p:NuGetAudit=true -p:NuGetAuditMode=all -p:NuGetAuditLevel=high -warnaserror:NU1900,NU1903,NU1904,NU1905
dotnet format whitespace RetailFlow.slnx --no-restore --include tests/RetailFlow.IntegrationTests/AccessPolicyTests.CatalogCache.cs
dotnet format whitespace RetailFlow.slnx --no-restore --verify-no-changes
dotnet build RetailFlow.slnx -c Release --no-restore
./scripts/test.ps1 -Coverage
./tests/ci/quality-gates.tests.ps1
node --test --test-reporter=tap tests/load/workload.test.mjs tests/ci/frontend-gates.test.mjs
./TestResults/ci-tools/actionlint/actionlint.exe .github/workflows/ci.yml .github/workflows/performance.yml
git diff --check
dotnet test tests/RetailFlow.IntegrationTests -c Release --no-build --no-restore --filter 'FullyQualifiedName~CheckoutUsesCommittedPrices|FullyQualifiedName~LostTerminalResponse|FullyQualifiedName~RestartedExpiryHosts|FullyQualifiedName~HundredSimultaneousExpirations' --logger 'trx;LogFileName=AuditRepeat.trx' --results-directory TestResults/audit-repeat --logger 'console;verbosity=minimal'
```

For a fresh run follow [the safety and tool prerequisites](quality-gates.md#reproduce-and-diagnose). The isolated negative cases intentionally stop test-owned containers or terminate child processes. Do not supply external connection overrides. The scanner used a temporary copy of existing files from `git ls-files --cached --others --exclude-standard -z` to exclude ignored local credentials and build outputs. The Windows tools were checksum verified in ignored `TestResults/ci-tools`. Run `./TestResults/ci-tools/gitleaks/gitleaks.exe dir <candidate-copy> --config .gitleaks.toml --redact=100 --no-banner --no-color` using the temporary directory in place of `<candidate-copy>`.

```powershell
Set-Location frontend
$env:CI='true'
npm.cmd ci --include=dev
npm.cmd audit --audit-level=high --include=dev
npm.cmd exec -- prettier --write e2e/stack/catalog.stack.ts e2e/stack/orders.stack.ts e2e/stack/environment.ts
npm.cmd run lint
npm.cmd run format:check
npm.cmd run build
npm.cmd run test:preview
npm.cmd run typecheck
npm.cmd test -- --reporter=default --reporter=json --outputFile.json=test-results/vitest.json
node ../scripts/check-frontend-tests.mjs vitest test-results/vitest.json
$env:PLAYWRIGHT_JSON_OUTPUT_FILE='test-results/browser.json'
npm.cmd run test:e2e -- --reporter=dot,json
node ../scripts/check-frontend-tests.mjs browser test-results/browser.json
$env:PLAYWRIGHT_JSON_OUTPUT_FILE='test-results/stack.json'
npm.cmd run test:e2e:stack -- --reporter=dot,json
node ../scripts/check-frontend-tests.mjs stack test-results/stack.json
$env:PLAYWRIGHT_JSON_OUTPUT_FILE='test-results/repeat.json'
npm.cmd run test:e2e:stack -- --grep 'associate corrects|MFA admin' --reporter=dot,json
```

The final filtered command checks repeatability only. Its two tests do not increase the full-suite count. The [CI gate](quality-gates.md) requires all six real-stack journeys.
