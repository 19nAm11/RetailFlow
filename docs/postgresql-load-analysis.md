# PostgreSQL under the mixed retail workload

## Decision

Keep the [account-only query](../src/RetailFlow.Infrastructure/Persistence/ApplicationAccessResolver.cs) for an empty store selection. The original plan scanned the store table with `id = ANY ('{}'::uuid[])`, rejected all ten stores, planned a membership subquery that never ran and sorted the result. The replacement selects only user ID and admin status. Both paths use the same issuer, subject, disabled and pending checks. Admin still requires MFA. Account-only checks grant zero store permissions. Store-scoped checks and the visibility predicate in the order query still run against live grants.

The measured benefit is less PostgreSQL work. The first two runs show **no end-to-end speedup**. Keep the existing indexes, authorization checks, inventory lock order and transaction boundaries.

## Evidence and method

The [earlier k6 reports](k6-baseline.md) measured client time and checked stock. They cannot attribute slow requests to SQL. These new runs on December 22, 2026 link the client summaries, seeded and reconciled counts, environment, statement statistics, transaction samples and actual read plans in each JSON file.

* A — [original query](test-evidence/postgresql/before.json), resolver Git blob `9ac21d4`.
* B — [account-only projection](test-evidence/postgresql/after.json), resolver Git blob `1c8fb3e`.
* C — [same projection with automatic preparation](test-evidence/postgresql/prepared.json), disposable API only. Npgsql settings were `Max Auto Prepare=32` and `Auto Prepare Min Usages=5`.

The checkout had local changes. A and B used identical runner files. C added the preparation switch and metadata. Compare the SHA-256 hashes of `seed.sql`, `baseline.js` and `workload.mjs` in each environment. The ephemeral issuer port in saved plan filters is masked. All IDs are synthetic.

Each run used one Release API, native k6 1.6.1 and Docker PostgreSQL 19.0 plus Keycloak on the [same workstation](k6-baseline.md#tested-environment-and-results). No worker, broker, cache or external ingress. PostgreSQL in Testcontainers reported `fsync=off`. These results cannot predict durable commit latency. Each fresh database had 10 stores, 1,000 products, 10,000 balances, 10,000 historical orders and one Associate with all ten memberships. Five seconds of warm-up created 15 orders. The 60-second schedule then issued 300 product reads, 480 inventory reads, 180 distinct two-line creates and 240 store-specific lists of 25 at a combined fixed 20 requests/s.

The [diagnostic harness](../tests/RetailFlow.IntegrationTests/PostgresLoadDiagnostics.cs) preloads `pg_stat_statements` in the disposable server, enables planning and I/O timing, runs `ANALYZE` and resets statement counters after warm-up. A separate unpooled monitor excludes its own SQL from statement tracking. Counters close before plans and reconciliation. Use `toplevel=true` and SELECT text prefixes for the read totals below. Nested trigger metrics can overlap parent costs. The plan section replays one captured example per eligible EF SELECT with its bound parameters under `EXPLAIN (ANALYZE, BUFFERS, TIMING OFF)` in a read-only transaction. These post-run examples cannot identify the worst individual request. They can differ from cached plans. Locking reads and writes are measured by statement statistics only.

## Same workload comparison

Times in milliseconds. HTTP percentiles come from k6. Transaction percentiles use nearest rank. Planning and execution totals sum PostgreSQL statement time over the measured minute.

| Metric | A · original | B · projection | C · projection + preparation |
| --- | ---: | ---: | ---: |
| Completed / errors / drops | 1,200 / 0 / 0 | 1,200 / 0 / 0 | 1,200 / 0 / 0 |
| HTTP p50 / p95 / p99 | 5 / 19 / 25 | 5 / 21 / 26 | 4 / 16 / 20.01 |
| Product / inventory p95 | 6 / 6 | 6 / 6 | 5 / 5 |
| Create / list p95 | 25.05 / 8 | 26 / 9 | 22 / 7 |
| Authorization planning / execution | 350.99 / 43.59 | 326.08 / 42.10 | 238.66 / 44.85 |
| Authorization shared buffer hits | 6,609 | 6,138 | 5,730 |
| Application SELECT calls / plans | 3,360 / 3,360 | 3,360 / 3,360 | 3,360 / 1,619 |
| Application SELECT planning / execution | 558.81 / 97.20 | 549.42 / 100.00 | 308.08 / 100.31 |
| Explicit transaction p50 / p95 / p99 | 11.98 / 17.64 / 24.21 | 13.39 / 18.12 / 23.59 | 10.28 / 14.83 / 19.27 |
| Longest committed transaction | 27.33 | 27.29 | 22.07 |
| Transaction observations / idle in transaction | 217 / 83 | 215 / 80 | 140 / 65 |
| Lock wait observations / deadlock delta | 0 / 0 | 0 / 0 | 0 / 0 |

**Authorization.** In A, 1,620 checks shared one query shape. Each request needed one scoped check. The order endpoints also performed 420 account checks before selecting a store. In B the 420 smaller statements used 54.33 ms of planning and 6.74 ms of execution. The scoped query still ran 1,200 times. Combined authorization planning fell 7.1% and buffer hits fell 7.1%. A's aggregated shape prevents isolating its account-only timing. Client p95 increased by 2 ms.

**Preparation.** Compared with B, C spent 43.9% less time planning application SELECTs. Inventory went from 480 plans to 12. The store-scoped access query still recorded 1,200 plans and the list recorded 245 for 240 calls. The SELECT totals exclude the driver's `SELECT pg_advisory_unlock_all()` in C. Pool reset behavior also changed from 3,000 `DISCARD ALL` calls to 3,000 sets of seven reset statements. Including planning, these reset statements took 87.63 / 93.35 / 87.39 ms respectively. No application SELECT recorded a shared block read or temporary write. PostgreSQL reported no increase in database temporary bytes. The database-level counters include the monitor and can lag.

**Transaction scope.** EF measured 180 explicit transactions per run from the async start callback through successful commit, including client work and round trips. Each [order transaction](../src/RetailFlow.Infrastructure/Persistence/IdempotencyExecutor.cs) includes the idempotency claim, locked prices, reservations, movements, outbox and claim completion. The timer excludes connection acquisition, implicit transactions and rollbacks. The monitor polled `pg_stat_activity` every 20 ms (3,005 polls per run). Counts are session observations, so a transaction can appear multiple times or be missed entirely. Short waits, pool queues and contention for a single hot SKU remain unverified. No evidence supports changing timeouts or relaxing locks.

**Limits.** All runs sustained the offered 20 requests/s. Each ended with 10,195 orders, 195 pending, 195 keys, 390 new reservations, 390 movements, 195 outbox entries and zero balance mismatches. One run per configuration cannot establish variance, capacity or causality for tail latency. Leave automatic preparation opt-in for the benchmark. Before enabling it on a deployment, repeat alternating trials with its actual pool, connection count, durable storage, grant distribution, store skew and more varied queries. Check per-connection memory, plan reuse, latency tails and stock correctness.

## Plans and request counts

* **Recent orders.** The [list query](../src/RetailFlow.Infrastructure/Persistence/StoreReadQueries.cs) used `ix_orders_store_history` with the requested store and order. It fetched 26 rows for a page of 25 plus cursor detection. The 240 calls returned 6,240 rows, with no per-row item reads or large sort. Small scans on the store, single account, empty pending table and ten memberships enforce live visibility. Removing these checks would alter store isolation.
* **Inventory and product.** The stock read uses `pk_products` and `pk_inventory`. The product detail uses `pk_products`. The order detail plan probes `uq_orders_store_creator` and `uq_order_items_store`, then probes the product key twice within one SQL statement. The SKU sort used 25 kB in A. None of the observed large-table reads supports another index. All-store histories, deep cursors, large grant tables and search filters need separate workloads.
* **N+1 and writes.** Each of the 180 requests had one set-based price read, one order detail read and two conditional stock updates. The 360 updates consumed 16.6 ms of execution in A. [Order creation](../src/RetailFlow.Infrastructure/Persistence/PostgresOrderCreation.cs) intentionally updates each SKU in PostgreSQL UUID order, checking available quantity and returning the locked balance for audit. This scales with cart length. The two-line mix cannot establish the cost for large carts. No per-row SELECT pattern appeared in the four operations.
* **Slowest write sample in A.** The 360 inventory movement inserts took 99.1 ms in aggregate, 0.275 ms on average and 5.21 ms at maximum. Nested statements include product, order, item and outbox consistency checks. An isolated maximum cannot attribute delay to a particular trigger or lock. Keep the integrity checks.

## Reproduction

From the root with PowerShell 7, the .NET SDK, local Docker and k6 1.6.1 on PATH, run each command separately.

```powershell
./scripts/k6.ps1 -Profile mixed -DatabaseDiagnostics
./scripts/k6.ps1 -Profile mixed -DatabaseDiagnostics -PrepareStatements
```

The current source produces B and C. To reproduce A in a separate copy of the same workspace, use the original resolver from `cb43ac8` with the same instrumented harness. Keep the database disposable. The reset is cluster-wide within that container. No manual extension setup or shared database credentials are required. Each invocation writes `TestResults/k6/<run>/postgres.json` alongside client metrics, raw k6 samples and database checks. Avoid concurrent builds or load runs. Check for equal per-operation completions, matching input hashes, zero drops, zero errors and successful reconciliation before comparing times.

## Regression verification

The [account-only regression test](../tests/RetailFlow.IntegrationTests/ApplicationAccessPersistenceTests.cs) intercepts the executed SQL and checks that a manager gets no store grants in the account-only path. It also covers admin MFA, pending, disabled and unknown accounts. All 47 selected PostgreSQL tests passed, including the endpoint permission matrix, store revocation, provisioning and order lists. All eight `node --test tests/load/workload.test.mjs` tests passed. The uninstrumented smoke run `ef996355865e48cc92c53c84ce7e24da` completed 62 requests with two expected shortages, no unexpected errors and successful reconciliation.
