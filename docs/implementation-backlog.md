# RetailFlow v1.0 implementation backlog

This backlog implements the approved [requirements](requirements.md), [user stories](user-stories.md), [business rules](business-rules.md), and [architecture](architecture.md) using the [database design](database.md) and [REST API contract](api-contract.md). Release evidence follows the [non-functional requirements](non-functional-requirements.md) and [threat model](threat-model.md). The repository currently contains design documents and the initial README. Every task below is planned.

## Priority and sizing

| Label | Meaning |
| --- | --- |
| `P0` | Critical foundation, inventory correctness, security, reliability, or release gate. |
| `P1` | Required v1.0 scope that can usually proceed in parallel after its dependencies are met. |
| `P2` | Optional extension. No v1.0 release task depends on it. |
| `S` / `M` / `L` | Relative complexity. `S` changes one bounded area, `M` spans a small workflow or integration, and `L` requires coordination across layers or concurrency/failure verification. These are planning estimates, not elapsed times. |

`Depends on` lists direct prerequisites only. Start tasks when those prerequisites pass their acceptance criteria. The release-critical work joins three tracks at `RLS-03` and `RLS-07`.

| Track | Release-critical sequence |
| --- | --- |
| Business correctness | Solution and PostgreSQL setup → data schemas and access policies → adjustments and atomic order create → terminal actions → Worker expiry → integration and recovery evidence. |
| Durable events | Outbox schema and atomic business writes → RabbitMQ publisher and consumer → restart, redelivery, and outage evidence. |
| Staff workflow and release | Identity integration and API contract → staff and Admin browser workflows → CI, private staging, security probes, and load evidence → release approval. |

## M0 — Solution and local development

| ID · task | Priority | Depends on | Size | Implementation | Tests / verification | Acceptance criteria |
| --- | --- | --- | --- | --- | --- | --- |
| FND-01 · Scaffold the solution | P0 | — | S | Create .NET 10 API, Application, Domain, Infrastructure, Worker, and xUnit test projects. Configure VS Code build/debug entry points. | Build the solution and inspect project references. | API and Worker start separately. Domain has no host, EF Core, or RabbitMQ dependencies. |
| FND-02 · Provision local dependencies | P0 | FND-01 | S | Add Docker Compose for PostgreSQL and RabbitMQ, environment examples, and local secret guidance. | Start both services from clean volumes. Inspect configuration for live credentials. | Dependencies report healthy using documented local configuration and no live secrets are tracked. |
| FND-03 · Create integration fixtures | P0 | FND-01 | M | Add xUnit Testcontainers fixtures for PostgreSQL and RabbitMQ with isolated test data. | Start each container, verify connectivity, and rerun fixture smoke tests. | Tests can create independent state and tear it down. DB transaction tests use real PostgreSQL. |
| FND-04 · Establish CI | P1 | FND-01, FND-03 | S | Add GitHub Actions restore, format, backend build, and test jobs with artifacts. Fail on skipped required suites or zero discovered tests. | Run the workflow and show a deliberate failing check blocks its job in a test branch. | Backend jobs execute on changes and expose build and test results. Frontend and release checks attach in later milestones. |
| FND-05 · Resolve identity and environment settings | P0 | — | M | Record OIDC provider, token revocation mechanism, Admin MFA policy, CI test identity strategy, rate settings, and telemetry retention. Verify the provider meets the API contract. | Staging identity proof checks API audience, MFA, and revocation before expiry. | The selected integration can enforce the documented security contract, with test credentials and settings provided through secrets. |
| FND-06 · Set up React and Vite | P1 | FND-01 | S | Scaffold TypeScript/React, Vite, same-origin development proxy, linting and build, and Playwright runner. | Build the frontend and run a browser smoke test in CI. | Staff UI boots locally and CI exposes the frontend build and smoke result. |

## M1 — Schema and API foundation

| ID · task | Priority | Depends on | Size | Implementation | Tests / verification | Acceptance criteria |
| --- | --- | --- | --- | --- | --- | --- |
| DB-01 · Map reference and access data | P0 | FND-02, FND-03 | M | Add EF Core/Npgsql configuration and the migration for stores, products, users, memberships, and access audit. | Apply to empty PostgreSQL and exercise unique identity/SKU and FK constraints. | Keys and deletion rules match the database design. Reapplying migrations preserves seeded records. |
| DB-02 · Map balances and orders | P0 | DB-01 | M | Map inventory, orders, items, reservations, and idempotency records. Include composite store keys and expiry indexes. | PostgreSQL constraint tests for negative balances, duplicate items or scoped keys, mismatched store or actor, and invalid timestamps. | Database rejects invalid rows and supports zero balances and legal order shapes. |
| DB-03 · Map outbox, movements, and inbox | P0 | DB-02 | M | Add delivery metadata, movement checks, event links, partial uniqueness, and consumer receipts. | Exercise duplicate terminal events/movements and illegal snapshot changes against PostgreSQL. | Cross-store movement references and duplicate terminal writes are rejected. One consumer receipt per event is enforced. |
| DB-04 · Provision demo data | P1 | DB-03, FND-05 | S | Add an idempotent controlled setup for two stores, three SKUs, and role fixtures. Source identity subjects from environment-specific configuration. | Run twice on clean PostgreSQL and verify record counts and assignments. | Demo setup is reproducible, covers Admin, Associate, Manager, and Viewer, and contains no credentials. |
| API-01 · Build HTTP contract primitives | P0 | FND-01 | M | Register `/api/v1`, JSON validation, ProblemDetails, `X-Correlation-ID`, request limits, and protected response caching rules. | Assert representative validation, unsupported media type, throttling, and unexpected-error responses. | API-generated errors follow the contract and match the response correlation ID without leaking exception details. |
| API-02 · Implement list primitives | P1 | API-01 | M | Implement integrity-protected keyset cursors, allowlisted filters/sorts, scope binding, and stable tie-breakers. | Exercise tied timestamps, invalid cursors, changed scopes, empty lists, and limit boundaries. | List operations can page deterministically without returning data outside the current scope. |
| API-03 · Implement health probes | P1 | API-01, DB-01 | S | Add public liveness and restricted readiness. Readiness checks PostgreSQL and startup requirements without relying on RabbitMQ. | Disconnect PostgreSQL and stop RabbitMQ independently. | Database loss fails readiness with a terse `503` while the responsive process stays live. Broker loss alone leaves readiness healthy. |
| ACC-01 · Integrate authentication and current grants | P0 | FND-05, API-01, DB-01 | M | Validate bearer credentials, issuer/audience, expiry and revocation. Resolve enabled users and permissions from current assignments. Apply Admin MFA and store-scoped policies. | Cover invalid, revoked, and expired credentials, denied roles, and cross-store attempts. | Protected routes return contract `401` or `403`. Revoking a grant changes the next protected request. |
| ACC-02 · Implement access administration | P0 | ACC-01, API-02 | M | Implement `/users/me`, Admin account reads/provisioning, and membership reads/grants/revokes. Write access audit alongside successful changes. | Test duplicate identity, invalid membership list, rollback, grant, revoke, and denied writes. | Admin can provision staff and grant one-store access. Unauthorized users cannot alter grants. Repeats write no extra access change. |

## M2 — Inventory and order workflows

| ID · task | Priority | Depends on | Size | Implementation | Tests / verification | Acceptance criteria |
| --- | --- | --- | --- | --- | --- | --- |
| INV-01 · Implement stock rules | P0 | FND-01 | S | Model whole-unit balances, availability, corrections, and reserve/release/consume deltas in Domain. | xUnit tests for last unit, zero availability, overflow, and corrections at the reserved boundary. | Every legal delta yields the expected balance. Invalid quantities and transitions are rejected. |
| INV-02 · Implement stock ledger transaction support | P0 | DB-03, INV-01 | M | Implement sorted inventory row locking and transactional movement/outbox persistence shared by adjustments and order actions. | Inject a post-write, pre-commit failure with PostgreSQL. Check actor, event ID, and before/after balances. | Failed commands persist no partial movement or event. Successful commands have traceable stock history. |
| INV-03 · Implement scoped reference and inventory reads | P1 | ACC-01, API-02, DB-03 | M | Add store, product, inventory, and movement queries with role and store filters. | Verify catalog item with no inventory row, cross-store ID substitutions, and audit visibility. | Read results match REST schemas, missing balances read as zero, and failures never masquerade as zero stock. |
| INV-04 · Implement stock adjustments | P0 | INV-02, ACC-01 | M | Add manager receipts and corrections, posted as signed deltas with a reason. Return movement details and `Location` after commit. | Real PostgreSQL tests for correction at or below reserved, audit attribution, and store scope. | Valid changes persist balance, one movement, and one event together. Invalid inputs change no rows. |
| ORD-01 · Implement order state rules | P0 | FND-01 | S | Model order quantities and the Reserved-to-terminal lifecycle. Pass an explicit database decision time to the rule. | xUnit cases before, at, and after expiry and for invalid transitions. | Every allowed transition and repeat matches the business rules, including unchanged state for conflicts. |
| ORD-02 · Implement atomic order creation | P0 | INV-02, ORD-01, ACC-01 | L | Implement validated carts, actor/operation key claim, deterministic item comparison, all-line reservation, deadline, and atomic history/event persistence. | Inject failure on a later line. Run the 20-request last-unit contention case and 10 equivalent-key requests, plus changed-cart conflict and lost response. | All lines commit or none. Available is never negative. Equivalent submissions bind one order and one event. |
| ORD-03 · Implement manual confirm and cancel | P0 | ORD-02 | M | Lock the order and inventory rows, sample database time after waits, apply terminal deltas, close reservations, and return the recorded outcome on repeat. | Verify exact stock deltas, confirm/cancel race, expiry boundary, and rollback. | One terminal state and one set of stock, audit, and event effects. Late or conflicting actions return `409`. |
| ORD-04 · Implement scoped order reads | P1 | ORD-02, API-02 | S | Add list and detail reads, status/date filters, stable sorting, and child-resource scope checks. | Exercise status filters, mismatched path store, and a tied-timestamp page. | List and detail responses match the API contract with no cross-store disclosure. |
| ORD-05 · Reconcile order and stock invariants | P0 | INV-04, ORD-03 | M | Add integration assertions comparing balances with open reservation sums and committed movement/event records. | Race a correction with a reservation and fault-inject a terminal write. | Zero reconciliation mismatches, missing events, or partial terminal effects in covered cases. |

## M3 — Worker, messaging, and telemetry

| ID · task | Priority | Depends on | Size | Implementation | Tests / verification | Acceptance criteria |
| --- | --- | --- | --- | --- | --- | --- |
| WRK-01 · Implement expiry processing | P0 | ORD-03 | M | Poll due pending orders in batches and use guarded terminal transitions with the Worker actor. Catch up after restarts. | Run at deadline, race multiple Workers and manual commands, and restart with overdue orders. | Overdue reservations release once. The Worker never confirms or cancels an order and never releases a future reservation. |
| WRK-02 · Provision RabbitMQ topology | P0 | FND-02, FND-03 | S | Declare durable bound queues, scoped publish/consume identities, and quarantine handling. | Assert bindings and allowed operations with Testcontainers. | Valid messages route to the intended queue and restricted identities cannot access unrelated queues. |
| WRK-03 · Implement outbox dispatch | P0 | INV-02, WRK-02 | M | Claim bounded batches with leases, confirm routed publications, preserve event IDs on retries, and update delivery metadata only under the active claim. | Simulate unroutable publish, broker loss, and restart after publish but before the delivery mark. | Unroutable events stay unpublished. Claims recover and retries preserve IDs without blocking business writes. |
| WRK-04 · Implement durable consumer | P0 | DB-03, WRK-02 | M | Validate envelope versions, quarantine invalid events, persist the processing result and unique receipt, and acknowledge after commit. | Force delivery twice and interrupt after commit but before acknowledgment. | One durable result per consumer/event ID. Invalid messages never change inventory. |
| WRK-05 · Verify failure recovery | P0 | WRK-01, WRK-03, WRK-04, ORD-05 | M | Build repeatable outage and expiry scenarios with recorded event and order IDs. | Expire the proposed 100-order burst and simulate a two-minute broker outage with up to 100 new events. | Healthy expiry is visible within 60 seconds of each deadline. The committed backlog drains within two minutes of broker recovery. |
| TEL-01 · Instrument requests and background work | P0 | API-03, WRK-01, WRK-03, WRK-04 | M | Add structured OpenTelemetry data for API outcomes, database contention, expiry, oldest unpublished events, publication, and consumer results. | Correlate one order and exercise fault paths with synthetic secret canaries. | Request, order, and event identifiers correlate across stages. Metrics use bounded labels and canaries appear in no log or trace. |

## M4 — Staff web UI and API publication

| ID · task | Priority | Depends on | Size | Implementation | Tests / verification | Acceptance criteria |
| --- | --- | --- | --- | --- | --- | --- |
| UI-01 · Sign in and select a store | P1 | FND-06, FND-05, ACC-02, INV-03 | M | Integrate provider sign-in, account context, and scoped store navigation. Render authentication and authorization failures. | Playwright sign-in, no assignments, store switching, and revocation cases. | Users see only stores in scope and do not retain access after revocation. |
| UI-02 · Show stock and orders | P1 | UI-01, ORD-04 | M | Build inventory lookup, order list/filter, details, and loading/error states. | Verify available equals on-hand minus reserved, status filtering, and database read failure display. | Authorized Viewers see read-only stock and orders with actionable failures. |
| UI-03 · Create and manage orders | P1 | UI-02, ORD-03 | M | Build multi-line cart, key reuse on transport retry, confirm/cancel interactions, and refreshed stock/status views. | Playwright order create, rejected cart, retry, confirm, cancel, and expired-order conflict. | Users can complete order flows from the browser. Rejected carts remain editable and retries create one order. |
| UI-04 · Adjust stock and review history | P1 | UI-02, INV-04 | S | Add manager adjustment and movement history views. | Playwright receipt, invalid correction, history filters, and Viewer restrictions. | Managers see committed adjustment and audit details. Viewers cannot submit or fetch protected audit data. |
| UI-05 · Manage staff access | P1 | UI-01, ACC-02 | S | Add Admin account provisioning and membership management, with actionable duplicate/validation errors. | Playwright provision, grant, revoke, and non-Admin denial. | Admin can complete controlled access workflows through the UI with the documented role restrictions. |
| API-04 · Publish and validate OpenAPI | P1 | ACC-02, INV-03, INV-04, ORD-03, ORD-04, API-03 | M | Publish the versioned contract for all 23 operations, including schema, response, header, and policy details. | Compare generated OpenAPI to contract and exercise representative response examples and errors. | The inventory of `/api/v1` operations matches the contract without undocumented debug routes. |

## M5 — Staging, verification, and release

| ID · task | Priority | Depends on | Size | Implementation | Tests / verification | Acceptance criteria |
| --- | --- | --- | --- | --- | --- | --- |
| RLS-01 · Package the hosts and document local setup | P1 | FND-04, FND-06, DB-04, WRK-03, WRK-04 | M | Build API, Worker, and web images. Document Compose, migrations, demo identities, and VS Code startup. | Use a clean checkout and empty volumes for local smoke. | Another developer can run UI, API, Worker, and dependencies with documented setup and no secrets in the repository. |
| RLS-02 · Prepare Azure staging | P0 | RLS-01, FND-05, TEL-01 | M | Configure HTTPS frontend, internal API, an always-active Worker, private PostgreSQL/RabbitMQ, credential separation, and gated migration and promotion jobs. | Run staging networking and migrations checks with a failed-migration and failed-readiness drill. | Images, revision, and schema status are recorded. A failed candidate receives no promoted traffic. |
| RLS-03 · Run release-candidate smoke | P0 | RLS-02, API-04, UI-03, UI-04, UI-05, WRK-05 | M | Deploy a candidate and capture browser, API, expiry, delivery, and telemetry evidence. | Run Playwright in staging and trace an order through the Worker and consumer. | All required browser workflows, health checks, expiry, and messaging succeed on the candidate with matching contract responses. |
| RLS-04 · Run security release checks | P0 | RLS-03 | M | Execute the full route/role matrix, Admin MFA and revocation checks, secret scanning, Azure ingress checks, and telemetry canaries. | Record evidence for ST-01 through ST-11 from the threat model. | No open Critical or High threat lacks a passing control. Remaining Medium and Low findings have an owner and disposition. |
| RLS-05 · Build the workload and run k6 | P0 | RLS-03 | M | Seed at least 10 stores, 1,000 SKUs, 10,000 balances, and 10,000 existing orders with stock sufficient for the test. Run 20 requests/sec for 10 minutes with the agreed 80/20 inventory-read/order-create mix. | Save actual mix, latency, failures, dropped iterations, and environment details. | Sustained offered load with no drops, inventory p95 ≤300 ms, order-create p95 ≤750 ms, and unexpected failures <1%. A miss must be diagnosed and rerun before release. |
| RLS-06 · Verify release recovery procedures | P0 | RLS-02, WRK-05 | M | Document compatible migration, rollback, and restart recovery, including how to inspect and replay retained outbox events safely. | Rehearse a failed rollout and an interrupted Worker delivery with known order/event IDs. | Recovery preserves committed stock, orders, and deduplication history and restores a healthy revision without skipping a failed migration check. |
| RLS-07 · Review evidence and approve v1.0 | P0 | RLS-03, RLS-04, RLS-05, RLS-06 | S | Tie candidate revision and images to CI, requirement, NFR, security, and deployment evidence. Record any remaining release blockers. | Verify the acceptance matrix below and confirm results belong to the candidate revision. | Every must-have gate passes and evidence is linked before release approval. |

## Optional enhancements

These tasks can follow v1.0. The listed dependencies represent required implementation capabilities and do not add release gates.

| ID · task | Priority | Depends on | Size | Implementation | Tests / verification | Acceptance criteria |
| --- | --- | --- | --- | --- | --- | --- |
| OPT-01 · Add scoped operational analytics | P2 | ORD-04, UI-02 | M | Implement order status counts for UTC creation ranges and current inventory snapshots, with store-scoped aggregates. | Verify time boundaries, empty results, and denied cross-store aggregate requests. | Counts and stock snapshots match the optional Viewer analytics story. |
| OPT-02 · Add low-stock alerts | P2 | INV-04, WRK-04 | M | Define per-store/SKU thresholds and process eligible stock events to surface potential reorder needs. | Replay events and cross thresholds in both directions. | Alerts are scoped and idempotent under redelivery. |
| OPT-03 · Add bulk catalog import | P2 | DB-04, ACC-02 | M | Define a controlled import contract, validate SKU and store data, and preview changes before applying them. | Exercise duplicate SKUs and rejected batches. | Invalid rows are reported and failed imports leave the agreed batch scope unchanged. |
| OPT-04 · Evaluate Redis for eligible reads | P2 | RLS-05 | M | Profile a demonstrated read bottleneck. If justified, cache a scoped non-authoritative read with a freshness limit and PostgreSQL fallback. | Compare baseline measurements, test revocation, and stop Redis during reads. | Document measured benefit and freshness behavior before enabling it. Authorization and stock write decisions remain PostgreSQL-backed. |
| OPT-05 · Add barcode lookup | P2 | INV-03, UI-02 | S | Add a scanner-friendly lookup that resolves a scanned catalog identifier in the selected store. | Exercise known, unknown, and malformed scans. | A scan finds the correct store-scoped item without changing stock. |

## Release acceptance matrix

| Product release criterion | Evidence tasks |
| --- | --- |
| AC-01 · Access control | ACC-01, ACC-02, UI-05, RLS-04 |
| AC-02 · Inventory and adjustment boundaries | DB-02, INV-01, INV-04, ORD-05 |
| AC-03 · Cart validation, atomicity, concurrency | INV-02, ORD-02, ORD-05 |
| AC-04 · Order retries | ORD-02, UI-03 |
| AC-05 · Terminal actions and expiry | ORD-01, ORD-03, WRK-01, WRK-05 |
| AC-06 · Transactional delivery | DB-03, WRK-03, WRK-04, WRK-05 |
| AC-07 · Browser flows and API contract | UI-01, UI-02, UI-03, UI-04, UI-05, API-04, RLS-03 |
| AC-08 · Local setup and deployed operation | RLS-01, RLS-02, RLS-03, RLS-04, RLS-06 |
| AC-09 · Load test | RLS-05 |
