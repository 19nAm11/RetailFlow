# RetailFlow security review

## 24 December 2026 · PostgreSQL publication blocker

The development and test default now uses official `postgres:19.0-alpine3.25` at `sha256:6b82e2d3451fb17269ec8993e3aaad8e02f8d729c8c207a0a3cb83a3e938b6b8`. The image runs PostgreSQL 19.0 on Alpine 3.25.1. It has no SQLite package in the inspected amd64 image and ships libxml2 `2.13.9-r5`. Neither CVE-2025-7458 nor CVE-2026-6653 appeared in the new scan. The previous `postgres:19.0-bookworm` digest was `sha256:4883da92f5782327992f60b6ce96c4f20040c73bad8486cf8c40f9ed4c0b578b`. Its Debian `libsqlite3-0 3.40.1-2+deb12u2` and `libxml2 2.9.14+dfsg-1.3~deb12u6` were real affected package matches. The original scan below remains historical evidence.

The selected digest was rescanned on 24 December 2026 at 05:02 UTC with Trivy 0.77.0 and vulnerability database schema 2, updated 23 December at 13:12:32 UTC. Raw evidence is in `TestResults/checkpoint-k-alpine/alpine.json`. Trivy reported 79 matches, including 32 High and one Critical. Its Critical match is CVE-2025-68121 for Go 1.24.6 in `gosu`. The reported fixed releases include 1.24.13 and 1.25.7. Binary-mode govulncheck 1.1.4 scanned the extracted executable and returned zero affected symbols. The TLS advisory was a module-only match for the same vendor binary previously analyzed. The raw finding remains visible and no scanner exception was added. Review the binary again after any digest change. Trivy lacked Alpine 3.25 end-of-life metadata. Alpine lists the branch in support through November 2028. [Go advisory](https://pkg.go.dev/vuln/GO-2026-4337) · [Alpine release support](https://alpinelinux.org/releases/)

The logical restore rehearsal used generated credentials and the repository development seed. Alpine passed the Compose health check. All 18 application tables reconciled by row counts and ordered row-content digests, and the restored restricted API role authenticated with the original test password and retained denial of schema creation and migration-history updates. Both images reported PL/pgSQL 1.0 and pg_stat_statements 1.13 available. A separate disposable Alpine instance successfully loaded and queried pg_stat_statements with the preload option. Bookworm reported libc collation version 2.36, and Alpine reported no libc collation version, so the base change uses a new volume and a logical restore. Existing volumes remain untouched. See the [migration and rollback procedure](local-postgresql.md#migrate-an-existing-bookworm-volume).

RF-SEC-08 is resolved for the new development pin. Legacy Bookworm volumes still require a logical migration and any retained Bookworm instance still carries the old package exposure. Production security acceptance remains open for credential revocation, change control and hosted deployment verification.

Fresh verification on Windows and Docker Linux amd64 passed locked .NET restore, Release build, formatting, 142 unit and 604 integration tests with zero failures or skips, and all coverage floors. Combined line and branch coverage were 94.37% and 84.18%. Each of three 500-request trials accepted 100 reservations, recorded 400 expected stock conflicts and had zero overselling or unexpected outcomes. Frontend lint, formatting, type checks, build and preview passed, along with 156 Vitest, 86 Chromium, six isolated full-stack and ten Node guard cases. Candidate and history secret scans reported zero findings. Rebuilt API, Worker and frontend images had zero High or Critical matches. Local evidence is under `TestResults/ci/acce8260558e462baaf5c755ebb7ea8d/`, `TestResults/order-concurrency/orders-500-5c17faca7f7a4e8182e8384906101f57.json` and `TestResults/image-scans/f3fe6751e1fa40b1971f1fad33af2ae1/`.

## 23 December 2026 · Baseline security review

**23 December 2026, UTC−05:00** • Base revision [69674d3](https://github.com/19nAm11/RetailFlow/commit/69674d3aaadcd7a722aababb5b0a56c18c711146) plus local security changes • [Threat model](threat-model.md) • [SEC-01 and SEC-02](non-functional-requirements.md)

**Decision — production security acceptance remains open.** The earlier Admin self-assignment finding was corrected locally, runtime/schema privileges and broker topology authority are now separated, and no cross-store disclosure was reproduced. The development PostgreSQL image retains two vendor-confirmed vulnerable library packages rated Critical by the image scanner. Issued-token revocation, deployment evidence and default-branch protection remain release blockers. See the [endpoint follow-up](authorization.md#endpoint-review-23-december-2026) and the findings below.

This is an engineering review of source, configuration, dependency advisories and local regression evidence. It covers the React client, ASP.NET Core API, Worker, persistence, local Compose services and CI. Business and fault tests used disposable services and fictional users. The GitHub checks used public read-only metadata. No hosted production service was tested for weaknesses.

## Ranked remediation backlog

Severity below records the assessed residual impact and, where specified, the scanner rating. The threat register rates inherent impact before mitigation. An unverified deployment control stays open even when the source has local safeguards. Owners below are proposed roles.

| Priority | ID | Severity | Finding | Owner | Due |
| --- | --- | --- | --- | --- | --- |
| 1 | RF-SEC-08 | Critical scanner rating, development image | PostgreSQL image retains vulnerable libsqlite3 and libxml2 packages | Database and platform | Before use outside isolated development, with weekly vendor review |
| 2 | RF-SEC-01 | High | API has no individual token revocation or account cutoff check | Identity and API | Before release |
| 3 | RF-SEC-02 | High | Worker shares RabbitMQ publish, consume and queue-monitoring authority | Messaging and platform | Before release |
| 4 | RF-SEC-06 | High | Public main branch has no reported protection or applicable rules | Repository maintainers | Before the next merge |
| 5 | RF-SEC-03 | Medium | Verify collector, gateway and trace redaction after application fixes | Worker and observability | Before central log export |
| 6 | RF-SEC-04 | Medium | Per-instance limits lack coordinated enforcement and pending-hold monitoring | API and operations | Before external traffic |
| 7 | RF-SEC-05 | Medium | Local controls verified, deployed headers and TLS still need verification | Frontend and ingress | Before external traffic |
| 8 | RF-SEC-07 | Low | Order denial contract clarified in ST-03 | API and QA | Resolved locally |
| 9 | RF-SEC-09 | Medium | Archive autodetection could skip ordinary source during secret scanning | Build owners | Resolved locally |

### RF-SEC-01 · Outstanding credentials · TH-01, ST-01

[JWT validation](../src/RetailFlow.Api/Authentication/ApiAuthentication.cs) verifies the signing key, RS256, exact discovery and token issuers, audience, lifetime with 30 seconds of skew, subject and issue time. [Local grants](../src/RetailFlow.Infrastructure/Persistence/ApplicationAccessResolver.cs) exclude disabled and pending accounts and resolve current memberships. Neither path checks the credential denylist or per-account cutoff required by the [OIDC design](oidc-authentication.md#credential-revocation-and-release-checks). Clearing browser state or terminating the provider session alone leaves the API without a signal to reject an otherwise valid issued token. The local realm sets 300 seconds. Hosted token lifetimes were not measured.

- [ ] Implement the documented durable issuer-scoped revocation and UTC cutoff check on every bearer-authenticated path, including onboarding. Store no raw credentials. Audit operator decisions and retain revocations through expiry plus accepted skew. Keep grant checks independent. [OWASP REST guidance](https://cheatsheetseries.owasp.org/cheatsheets/REST_Security_Cheat_Sheet.html#jwt)
- [ ] Require tests for individual revocation, cutoff equality, a fresh sign-in, cross-instance visibility, restart and lookup failure. Expect 401 for revoked credentials and 503 with no protected result or mutation when the lookup is unavailable. Keep the same-token membership-revocation tests.

### RF-SEC-02 · Broker authority · TH-08, TH-09, ST-08, ST-09

[MessagingOptions](../src/RetailFlow.Infrastructure/Configuration/MessagingOptions.cs) exposes one connection URI per process. The original configuration gave the normal Worker topology declaration rights. The Worker now uses passive checks and the topology command runs under a separate operator credential. Recovery has its own credentials. The publisher, consumers and dead-letter monitoring remain hosted in one Worker and require the union of those runtime rights. [Infrastructure access and verification](infrastructure-access.md)

- [x] Provision topology under a separate bootstrap identity and use passive verification in normal processing. Separate runtime and recovery credentials and restrict their resource permissions.
- [x] Exercise restricted worker operations against PostgreSQL and RabbitMQ. Check that runtime accounts cannot modify schemas, bypass audit guards, administer queues or publish to unrelated exchanges. Verify that a deleted queue remains absent after a normal consumer's attempted reconnect and that delivery resumes after an authorized topology restoration.
- [ ] Evaluate separately deployed publisher, per-queue consumers and monitoring so no process receives the combined queue permissions unnecessarily. Verify hosted grants, TLS, network policy and credential rotation before promotion.

### RF-SEC-03 · Exception logging · TH-10, ST-10

The original review found raw database exceptions in both expiry paths. The [shared formatter](../src/RetailFlow.Infrastructure/Observability/OperationalLogging.cs) now uses approved fields, bounded failure categories and typed correlation scopes. Routine application logs exclude credentials, personal identifiers, message bodies and arbitrary exception text. See [retained data and validation](operational-logging.md). No actual credential disclosure was established.

- [x] Use a stable event code, safe failure category, retry outcome and approved correlation fields. Review provider and framework categories and attached scopes. Keep sensitive-data and verbose database error logging off.
- [x] Check API and Worker process output with synthetic values, including invalid startup and dependency failures. Test the static proxy, JWT failures, body handling and expiry rollback.
- [ ] Verify the deployed gateway, identity provider, infrastructure diagnostics and telemetry exporters. Confirm reader permissions and retention in the deployed environment. [OWASP logging guidance](https://cheatsheetseries.owasp.org/cheatsheets/Logging_Cheat_Sheet.html#data-to-exclude)

### RF-SEC-04 · Resource limits · TH-07, ST-07

[API request limits](api-request-limits.md) now cover peers before JWT validation, anonymous traffic, profile and invitation requests, order creation, general reads, writes and health probes. Counters are local to each process. Cumulative pending holds remain a separate risk.

- [ ] Tune budgets with representative traffic. Add coordinated limits across replicas and alerts for pending units and throttles. Preserve bounded retry and release operations.
- [x] Cover 429 responses and retry guidance, unchanged rejected writes, caller isolation, closure access and idempotency across two hosts sharing PostgreSQL. [Regression tests](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.RateLimits.cs)
- [x] Verify local fixed-window recovery with a [loopback check](api-request-limits.md#regression-evidence).
- [ ] Verify shared edge limits and independent provider throttling under bounded staging traffic.

### RF-SEC-05 · Browser and HTTP controls · TH-02, TH-11, ST-02, ST-11

The [HTTP security configuration](http-security.md) now restricts API origins and requires HTTPS outside loopback development. Local Nginx and Chromium checks verified the framing policy on the built site. Effective external headers, TLS and ingress logs remain unverified.

- [x] Enforce frame denial and limit scripts, objects, base URLs and connections in the production build. Chromium loaded the built demo and blocked embedding the workspace. [OWASP framing guidance](https://cheatsheetseries.owasp.org/cheatsheets/Clickjacking_Defense_Cheat_Sheet.html)
- [ ] Verify deployed gateway headers on direct, callback, error and workspace routes. Test framing denial and normal login/logout in a browser. Require HTTPS before any protected response, configure HSTS at the trusted edge after TLS validation and verify the edge does not cache private API responses or log callback parameters. [OWASP HTTP headers](https://cheatsheetseries.owasp.org/cheatsheets/HTTP_Headers_Cheat_Sheet.html)

### RF-SEC-06 · Change control · TH-09, ST-09

On 23 December the public GitHub branch API returned `protected=false` for `main` at the reviewed SHA and its branch-rules endpoint returned no applicable rules. [CI](../.github/workflows/ci.yml) uses read-only contents permissions, pinned actions, a candidate scan and an aggregate quality gate. The aggregate includes dependency and runtime image scans, and static checks reject privileged verification workflows.

- [ ] Require PRs, review of sensitive workflow changes and the **PR quality gate** on the default branch. Restrict bypass, deletion and force pushes. Verify the effective rules and a blocked failing check using a non-production repository or policy preview. No settings were changed in this review.

### RF-SEC-07 · Denial semantics · TH-03, ST-03

ST-03 now distinguishes 401, 403 and 404. The [authorization contract](authorization.md) and [order endpoints](../src/RetailFlow.Api/Orders/OrderEndpoints.cs#L87) intentionally conceal out-of-scope order IDs behind 404. Removing that behavior could reveal existence.

- [x] Clarify ST-03 to distinguish missing authentication (401), forbidden known store scope (403) and invisible orders (404). Keep parity between absent and invisible orders for details, history and terminal actions, including safe error bodies and zero side effects.

### RF-SEC-08 · Critical image advisory disposition · TH-09, ST-09

Trivy 0.77.0 scanned the pinned development images with the 23 December 2026 vulnerability database (13:12 UTC). The PostgreSQL Bookworm image had 131 High and four Critical package matches. The other four development services had zero Critical matches, with High counts of 10 RabbitMQ, nine Redis, three Mailpit and one Keycloak. Keep these services isolated and follow the vendor patch and review procedure in [dependency security](dependency-security.md). The following dispositions retain the original scanner severity and distinguish verified package exposure from executable evidence. Full advisory counts and raw reports are retained locally.

| Advisory and component | Evidence | Disposition and mitigation |
| --- | --- | --- |
| CVE-2025-7458, libsqlite3-0 3.40.1-2+deb12u2 | Debian lists Bookworm as vulnerable and Trixie as fixed. PostgreSQL's executable linkage did not include SQLite in the audited image. The vulnerable SQLite query requires SQL access to that engine. | Open package exposure. Keep this image in the dedicated loopback-only development environment. Review vendor fixes or a tested clean-image transition. [Debian advisory](https://security-tracker.debian.org/tracker/CVE-2025-7458) |
| CVE-2026-6653, libxml2 2.9.14+dfsg-1.3~deb12u6 | Debian lists Bookworm and Trixie as vulnerable with a postponed/minor issue disposition. The PostgreSQL executable links libxml2. No RetailFlow XML endpoint or arbitrary SQL input path was identified. | Open package exposure. Retain database network restrictions and separate credentials. Move to an approved patched image or tested fresh compatible base before deployment. [Debian advisory](https://security-tracker.debian.org/tracker/CVE-2026-6653) |
| CVE-2023-45853, zlib1g 1:1.2.13.dfsg-1+deb12u1 | The affected code is in MiniZip. Debian explains that Bookworm's zlib source does not build the vulnerable component. Neither MiniZip package was installed in the pinned image. | Package-level scanner match dispositioned for this specific image. Reassess when the image or installed package set changes. [Debian advisory](https://security-tracker.debian.org/tracker/CVE-2023-45853) |
| CVE-2025-68121, Go 1.24.6 in gosu 1.20 | The official Go advisory affects TLS session resumption. Binary-mode govulncheck 1.1.4 scanned the exact gosu executable and reported zero symbol-level findings, three package-level matches and 61 module-level matches. GO-2026-4337 appeared only at module level, with no affected TLS package or symbol trace. The executable SHA-256 matches the vendor release. | Module-version scanner match dispositioned using executable evidence. Keep the scanner finding visible and revisit with the next base digest. [Go advisory](https://pkg.go.dev/vuln/GO-2026-4337) and [gosu policy](https://github.com/tianon/gosu/blob/master/SECURITY.md) |

The upstream Bookworm tag still resolved to the same pinned digest. Separately scanned PostgreSQL 19 Trixie and Alpine 3.25 images had two and one Critical package matches respectively. Alpine's sole Critical match was the same gosu module advisory, and its executable had the identical SHA-256 (`b1892636c281590f34bc63c1118f058cd9de66c4ea463772e3909672d8b302ac`). A fresh disposable PostgreSQL 19 Alpine 3.25 instance at digest `sha256:6b82e2d3451fb17269ec8993e3aaad8e02f8d729c8c207a0a3cb83a3e938b6b8` passed 21 selected migration, permission-matrix, inventory-contention and idempotency cases. This is a viable candidate for further migration testing. A base-family change needs a reviewed migration plan, a tested logical backup and restore, collation and index verification, and the full stock/order regression suite. Existing PostgreSQL volumes remain untouched. See [dependency patching](dependency-security.md) and [database provisioning](infrastructure-access.md).

- [ ] Database and platform owners must resolve or formally disposition the two outstanding vulnerable libraries and approve exact deployment image digests before promotion. Keep development images isolated during remediation.
- [ ] Verify hosted dependency networking, TLS, workload and migration permissions, and the registry image's architecture-specific scans. Do not promote the documented development stack as a production release.

### RF-SEC-09 · Secret scanning coverage · TH-09, TH-10

A Gitleaks candidate scan with automatic archive extraction reported Brotli read errors for two ordinary C# files while returning success. That invocation alone could not establish source coverage. The new [candidate scanner](../scripts/scan-secret-candidate.sh) stages tracked and non-ignored files and scans plain contents independently of archive detection. Gzip reports are expanded explicitly and other recognized archives are scanned separately. Scanner read errors fail candidate verification even when the scanner exits successfully. [Regression checks](../tests/ci/secret-scan.tests.sh) exercise detection and redaction of a synthetic marker in plain source and gzip evidence, rejection of corrupted gzip input and incomplete reads, and acceptance of a clean fixture.

## Comparison with the threat register

“Covered locally” means the named checks ran against the reviewed code. Partial rows have important open criteria. This table preserves the [original threat ratings](threat-model.md#severity-and-threat-register).

| Threat / check | Inherent severity | Assessment and evidence |
| --- | --- | --- |
| TH-01 / ST-01 | High | **Partial.** [JWT tests](../tests/RetailFlow.IntegrationTests/JwtAuthenticationTests.cs) cover missing, query-only, malformed or invalid credentials, issuer, audience, signature and expiry. [Provisioning tests](../tests/RetailFlow.IntegrationTests/UserProvisioningTests.cs) cover invitation opt-in, client and group checks, pending access, parallel first sign-in, attempted privilege assignment and throttling. The [local Keycloak realm](../config/keycloak/retailflow-dev-realm.json) closes registration, restricts callback and origin and enables brute-force protection. RF-SEC-01 and hosted checks remain. |
| TH-02 / ST-02 | High | **Partial.** [SPA session](../frontend/src/shared/auth/session.ts) uses code flow with PKCE, an in-memory user store and temporary transaction state in session storage. It cleans the callback and restricts [return paths](../frontend/src/shared/auth/returnPath.ts). [API requests](../frontend/src/shared/api/transport.ts#L107) use same-origin bearer headers, omit cookies and reject redirects. Cookie-based antiforgery is inapplicable to this API mode. The browser suite covers callback rejection and expiry. The API grants cross-origin access only to configured HTTPS origins. No raw HTML sink was found in the reviewed React source. The real local catalog/stock Playwright journey now submits HTML-shaped product names and receipt reasons through the API, checks literal text in the DOM, and verifies no probe element or handler executes. Verify RF-SEC-05 at ingress. |
| TH-03 / ST-03 | High | **Covered locally.** [Permission matrix](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.PermissionMatrix.cs) covers 14 principals. [Store resolution](../src/RetailFlow.Infrastructure/Persistence/ApplicationAccessResolver.cs) intersects grants across every requested store. [Analytics](../src/RetailFlow.Api/Analytics/SalesAnalyticsEndpoints.cs) validates up to 100 distinct stores before querying. [Visible order queries](../src/RetailFlow.Infrastructure/Persistence/StoreReadQueries.cs) use current access. Closure rechecks the actual store. Creation authorizes before resolving an existing key. [Revoked replay tests](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.PostgreSql.cs#L126) cover revoked membership and disabled accounts. [Catalog routes](../src/RetailFlow.Api/Products/StoreCatalogEndpoints.cs) check store read before [cache lookup](../src/RetailFlow.Api/Products/StoreProductCache.cs). Cached summaries contain product ID, SKU and name, with no stock, price or authorization decision. |
| TH-04 / ST-04 | Critical | **Covered locally.** [Policies](../src/RetailFlow.Api/Authentication/ApplicationAuthorization.cs) require both a current local Admin grant and configured MFA evidence. Staff writes require active store membership. [Target checks](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.StoreBoundaries.cs) reject Admin self-assignment, promotion and reactivation. [Onboarding](../src/RetailFlow.Api/Users/UserEndpoints.cs#L72) derives identity from validated claims and accepts no role input. [Directory writes](../src/RetailFlow.Infrastructure/Persistence/ApplicationUserDirectory.cs) record approvals and membership changes. [Same-token checks](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.cs) verify removal takes effect on the next request. Hosted claim issuance still needs validation. |
| TH-05 / ST-05 | High | **Covered locally.** [HTTP defaults](../src/RetailFlow.Api/Http/ApiHttpDefaults.cs) cap request bodies at 64 KiB, reject duplicate and unknown JSON properties, enforce strict numeric fields and reject duplicate query parameters. [Error contracts](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.ErrorContracts.cs) and [stock tests](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.StockInvariants.cs) check malformed input, invalid quantities, rollback, movement reasons and actors. The [inventory query review](inventory-query-review.md) covers parameter binding, sort and filter allowlists, and the atomic reservation guard. Reconcile real physical counts separately. |
| TH-06 / ST-06 | High | **Covered locally.** [Concurrent retries](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.OrderIdempotency.cs), [terminal races](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.OrderTerminalRaces.cs) and [redelivery](../tests/RetailFlow.IntegrationTests/OrderAnalyticsProjectionTests.Redelivery.cs) check one committed effect. This does not establish exactly-once transport. |
| TH-07 / ST-07 | Medium | **Partial.** Local tests cover the 64 KiB boundary, 50-line [cart limit](../src/RetailFlow.Application/Orders/OrderCart.cs), page validation, per-instance throttling and distinct-key pressure. Cross-replica enforcement remains open under RF-SEC-04. |
| TH-08 / ST-08 | High | **Partial.** [Consumer tests](../tests/RetailFlow.IntegrationTests/RabbitMqAuditConsumerTests.cs) cover acknowledgement, retry, dead lettering and restart. Projection tests include duplicate and unsupported-version handling. [Restricted account tests](infrastructure-access.md#automated-regression-and-evidence) cover local topology and recovery role denials. Hosted identity and network evidence remain pending. |
| TH-09 / ST-09 | Critical | **Partial and release-blocking.** The [local configuration](infrastructure-access.md) uses loopback-published ports, separated infrastructure networks, dedicated API and Worker logins and separate migration, topology, recovery and rebuild identities. Real restricted-account tests and secret-reference checks pass. Candidate source and image scans are reported below. The production dependency network, TLS, deployed identity permissions and secret rotation remain unverified. RF-SEC-06 and RF-SEC-08 remain open. |
| TH-10 / ST-10 | High | **Partial.** [Local validation](operational-logging.md) covers structured application logs, scopes, synthetic secrets and operational correlation. External collectors, trace export and deployed access controls still need RF-SEC-03. |
| TH-11 / ST-11 | Low | **Covered locally.** [Endpoint inventory tests](../tests/RetailFlow.IntegrationTests/HealthAndOpenApiTests.cs) compare [44 operations](../tests/RetailFlow.IntegrationTests/ApiSurface.cs) and challenge anonymous callers for all 40 protected operations. Four probe routes expose terse liveness or [peer-restricted readiness](../src/RetailFlow.Api/Health/HealthProbeAccess.cs). Development OpenAPI is loopback-restricted. Confirm gateway behavior separately. |

## Release evidence still required

The [threat model](threat-model.md#severity-and-threat-register) blocks promotion while Critical or High controls lack evidence. These items are verification tasks, not findings of actual compromise.

- [ ] **Identity team, ST-01/ST-04.** In an isolated hosted tenant, verify equivalent unknown-user and wrong-password responses, bounded login throttling, required Admin MFA, claim mapping, recovery, invitation delivery and access-token lifetime. Verify new users cannot choose roles.
- [ ] **Platform and database teams, ST-08/ST-09.** Record ingress and private dependency routes, certificate validation, secret references and rotation evidence. Repeat the confirmed local runtime-role denials with exact hosted logins. Verify untrusted CI has no deployment credentials, enforce branch protection and disposition the outstanding development image findings.
- [ ] **Platform and QA, ST-02/ST-10/ST-11.** Verify actual gateway routing, allowed origins, forwarded traffic, log redaction, header policy and external route inventory in a release candidate. Verify the proxy cannot expose readiness or development diagnostics through a trusted internal peer.
- [ ] **Build owners, ST-09.** Follow the [dependency audit and patching procedure](dependency-security.md). Local candidate scans now cover application images and development services. Record the deployed OS, registry digests, architectures and outstanding advisory decisions before release.

## Evidence and reproduction

Local environment — Windows, .NET SDK 10.0.405, .NET runtime 10.0.16, Node 24.24.0, npm 11.21.3, Docker Desktop Linux 29.10.1, Chromium, pinned PostgreSQL 19.0 and RabbitMQ 4.4.2. The backend suite includes real disposable persistence, broker fault scenarios and request-level security assertions. The six real-stack browser cases use disposable Keycloak, PostgreSQL and the API. No production database or account was used.

| Check | Observed result |
| --- | --- |
| Locked NuGet restore and vulnerability audit | Eight projects including the standalone catalog benchmark, zero reported direct or transitive advisories. Release compilation and whitespace verification passed. |
| npm | Fresh locked install, 266 packages audited including dev dependencies, zero reported vulnerabilities. Frontend lint, formatting, TypeScript, build and preview passed. |
| Backend initial full suite | 142 unit cases passed. Integration 603 passed, one failed, zero skipped. The failure expected an unprivileged consumer to recreate a deleted queue, which conflicts with the earlier runtime privilege change. |
| Corrected broker recovery case | 1 passed against real RabbitMQ with a restricted worker and explicit operator restoration. The test now covers the missing-queue outage and verified post-restoration delivery and acknowledgement. |
| Backend final full suite | 142 unit and 604 integration cases passed, zero failed or skipped. All required TRX cases and combined coverage floors passed. The full integration rerun completed in 10m 48s. |
| Frontend component suite | 156 passed in 15 files. |
| Browser regression suite | 86 Chromium cases passed, zero failed, skipped or flaky. Uses simulated provider/API behavior for failure paths. |
| Real-stack browser suite | Six cases passed, zero failed, skipped or flaky. Covers login, MFA, protected actions, order and inventory workflows and logout. The catalog/receipt case persisted hostile HTML-shaped text through the normal API and checked literal rendering without creating probe elements or executing handlers. |
| PostgreSQL alternate base | 21 selected cases passed on a fresh Alpine 3.25 image, including the 14 permission-matrix principals, migrations, stock contention and idempotency. This is additional compatibility evidence and does not represent a persistent volume upgrade. |
| CI and infrastructure guards | Secret-reference, CI role and workflow pin checks, five-service network policy, image policy regression checks, quality-gate failure checks, Node workload/guard tests (10 passed) and actionlint passed. |
| Operational logging | Four isolated API and Worker process checks passed for valid and invalid startup configuration with synthetic private markers. |
| Rebuilt application containers | Three constrained runtime smoke tests passed. API refused plaintext HTTP with `https-required`, frontend route and API-path denial passed, Worker remained running while its dependencies were unavailable. |
| Trivy 0.77.0 | API and Worker each have 26 medium findings, zero high or critical. Frontend has zero findings. PostgreSQL development image has four Critical scanner matches with dispositions above. RabbitMQ, Redis, Mailpit and Keycloak had zero Critical matches. |
| GitHub dependency review | Four full action pins matched upstream release tags. Zero published GitHub Actions advisories for the queried releases. |
| Secret review | Gitleaks 8.30.1 detected zero secrets in 26 reachable commits and merge diffs, the candidate file copy with explicit gzip expansion, and compiled browser assets. The scan's known fingerprint rule exception remains narrow. |
| Branch control | Public GitHub metadata reported protection disabled and zero applicable branch rules on `main`. |

Both full-suite attempts executed three 500-request reservation trials. In each trial, 100 requests succeeded and 400 received the expected insufficient-stock result, with zero unexpected outcomes and zero overselling. PostgreSQL recorded 100 on hand, 100 reserved, zero available, zero duplicate keys and 100 orders. The reports are `TestResults/order-concurrency/orders-500-d354f5a3fc7640ddac34b0584a3179bd.json` and `TestResults/order-concurrency/orders-500-993b24abd2a2458e8fa280ad1ac97ce2.json`.

The earlier [Checkpoint J acceptance report](checkpoint-j-acceptance-report.md) and [infrastructure access evidence](infrastructure-access.md) are separate historical runs. Counts in this review refer to the current local working revision.

The final required backend and frontend suites executed 994 passing test cases in total. The 21 Alpine compatibility cases, corrected broker rerun and the independent CI guard tests are additional checks with overlapping coverage. The final combined Coverlet results were 94.37% line and 84.18% branch coverage under the existing exclusion policy. The Domain and Application line/branch results were 96.56%/95.02% and 98.80%/97.01% respectively. All assembly-specific floors passed. Coverage measures exercised code and does not establish security by itself.

### Reproduce

Use PowerShell 7.3 or newer, the repository SDK, Node, verified Gitleaks and Trivy installations, Git Bash on Windows and local Docker. The full suite refuses external PostgreSQL and RabbitMQ test overrides. Do not point the fault tests at production or a shared service.

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
dotnet restore RetailFlow.slnx --locked-mode --no-http-cache -p:NuGetAudit=true -p:NuGetAuditMode=all -p:NuGetAuditLevel=low -warnaserror:NU1900,NU1903,NU1904,NU1905
dotnet restore benchmarks/catalog-http-benchmark/CatalogBenchmark.csproj --locked-mode --no-http-cache -p:NuGetAudit=true -p:NuGetAuditMode=all -p:NuGetAuditLevel=low -warnaserror:NU1900,NU1903,NU1904,NU1905
dotnet list RetailFlow.slnx package --vulnerable --include-transitive --no-restore
dotnet list benchmarks/catalog-http-benchmark/CatalogBenchmark.csproj package --vulnerable --include-transitive --no-restore
dotnet format whitespace RetailFlow.slnx --no-restore --verify-no-changes
dotnet build RetailFlow.slnx -c Release --no-restore
./tests/ci/operational-logging.tests.ps1
./scripts/test.ps1 -Coverage
./tests/ci/secret-settings.tests.ps1
./tests/ci/infrastructure-network.tests.ps1
./scripts/check-dependencies.ps1 -Online
./tests/ci/image-policy.tests.ps1
./tests/ci/quality-gates.tests.ps1
node --test tests/load/workload.test.mjs tests/ci/frontend-gates.test.mjs

$env:RUNNER_TEMP = (New-Item -ItemType Directory -Force TestResults/secret-scans).FullName.Replace('\','/')
$scanner = (Get-Command gitleaks).Source.Replace('\','/')
gitleaks git . --log-opts="--all --diff-merges=first-parent" --config .gitleaks.toml --redact=100 --no-banner
bash scripts/scan-secret-candidate.sh $scanner
bash tests/ci/secret-scan.tests.sh $scanner

Push-Location frontend
try {
    $env:CI = 'true'
    npm ci --include=dev
    npm audit --include=dev --audit-level=low
    npm run lint
    npm run format:check
    npm run build
    npm run test:preview
    npm test -- --reporter=default --reporter=json --outputFile.json=test-results/security-review-vitest.json
    node ../scripts/check-frontend-tests.mjs vitest test-results/security-review-vitest.json
    $env:PLAYWRIGHT_JSON_OUTPUT_FILE = 'test-results/security-review-browser.json'
    npm run test:e2e -- --reporter=dot,json
    node ../scripts/check-frontend-tests.mjs browser test-results/security-review-browser.json
    $env:PLAYWRIGHT_JSON_OUTPUT_FILE = 'test-results/security-review-stack.json'
    npm run test:e2e:stack -- --reporter=dot,json
    node ../scripts/check-frontend-tests.mjs stack test-results/security-review-stack.json
} finally { Pop-Location }

gitleaks dir frontend/dist --config .gitleaks.toml --redact=100 --no-banner
./scripts/build-images.ps1
./tests/ci/runtime-images.tests.ps1
./scripts/scan-images.ps1
```

The local image build used separate publish artifacts so it could run alongside coverage instrumentation. See [runtime image checks](dependency-security.md#repeat-the-checks). Test reports, detailed vulnerability results and browser JSON stay in ignored test-result directories. Preserve only sanitized evidence in shared reports.

| Evidence | Local report path |
| --- | --- |
| Initial backend full suite | `TestResults/ci/54270f42a3d545cf988c9adc06611e1e/` |
| Corrected broker restoration test | `TestResults/security-review/broker-restoration.trx` |
| Final backend full suite | `TestResults/ci/7ca193c2412840dab120e645e1206c81/` |
| Frontend reports | `frontend/test-results/security-review-vitest.json`, `security-review-browser.json`, `security-review-stack.json` |
| PostgreSQL candidate tests | `TestResults/security-review/postgres-alpine-candidate.trx` |
| Fresh runtime/base/development image reports | `TestResults/image-scans/98befdbcd9e14bc8b17ae14d8b188c75/` |
| PostgreSQL advisory scans and binary evidence | `TestResults/security-review/dev-images/`, `alternates/`, `postgres-critical/govulncheck.json` |

### Security acceptance status

The 11 threat scenarios have been rechecked with the original severity ratings. Every reported Critical image match has a documented disposition, but two underlying vulnerable development-image packages remain open. TH-04 has local role and store authorization evidence. TH-09 remains partially verified because hosted access, actual deployment images, network exposure, secret rotation and change controls have yet to be demonstrated. The missing issued-token revocation check remains a High finding. Production security acceptance remains open.
