# API load profiles and baseline

The [performance workflow](../.github/workflows/performance.yml) schedules `mixed` for Mondays at 04:23 UTC and offers all six profiles for manual runs. [PR quality gates](quality-gates.md) exercise workload logic and database concurrency on every change. Hosted runner timing is useful for diagnosis only. Use a representative deployment for capacity decisions.

Use the **mixed** profile for a repeatable local comparison of the four staff operations. The synthetic mix models an associate looking up products and stock, checking recent orders and occasionally reserving a cart. Production usage patterns are unknown. The **perf01** profile preserves the separate [release workload](non-functional-requirements.md#initial-workload-assumptions).

The isolated k6 host sets peer, read and order-creation budgets to 100,000 per minute each because all virtual users share one peer and one subject. These runs measure capacity under that test configuration. A 429 still fails the operation. Use the [API limits tests](api-request-limits.md#regression-evidence) for enforcement. Historical runs predate these limits.

Use [smoke, load, stress and soak](#virtual-user-profiles) to vary concurrent users. All profiles run against an isolated local API. The runner accepts a local Docker socket or named pipe and has no external service URL option.

For SQL timings, read plans, lock samples and transaction durations, run `pwsh -NoProfile -File scripts/k6.ps1 -Profile mixed -DatabaseDiagnostics`. The optional `-PrepareStatements` switch tests Npgsql automatic preparation on the disposable API only. Compare like-for-like instrumented runs using the [PostgreSQL analysis and evidence](postgresql-load-analysis.md).

## Tested environment and results

The December 22, 2026 runs used one workstation. Each run started a new PostgreSQL database, identity provider and API. Only the loopback API received measured traffic. No shared or external service was a load target.

| Component | Measured configuration |
| --- | --- |
| Load generator and API host | Windows build 10.0.26300, AMD Ryzen 7 H 255, 8 cores, 16 logical processors, 31.27 GiB OS-reported physical memory |
| Generator | Native Windows x64 k6 v1.6.1, one process on the API host |
| API | One ASP.NET Core Kestrel replica in Release configuration, .NET SDK 10.0.404, loopback HTTP |
| Containers | Docker Desktop engine 29.10.1, 16 logical processors and 15.26 GiB memory shared across Linux containers. The Docker allocation shares the workstation's hardware. |
| Database | PostgreSQL 19.0, 10 stores, 1,000 products, 10,000 balances and 10,000 historical orders before traffic. PostgreSQL reported 30,439,967 bytes (29.03 MiB) after seeding. |
| Authentication | Keycloak 26.8.2, one disposable Associate identity across the stores |
| Excluded | External ingress, remote network, Redis, RabbitMQ and background workers. Orders stay pending and the outbox grows. This limits conclusions about long runs and expiry. |

The links below contain run IDs, environment and workload hashes, initial and final database checks, operation metrics and stage summaries. The recorded revision had uncommitted changes. The database sizes use `pg_database_size` and exclude cluster-wide WAL. Request rates include ramp-up, recovery and drain. Conflicts count validated shortage responses only.

| Run | Peak VUs | Requests | Req/s | p50 / p95 / p99 ms | Expected conflicts | Unexpected errors | Orders created | Final DB MiB |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| [Smoke](test-evidence/k6/smoke-run.json) | 2 | 62 | 4.04 | 7 / 59.50 / 273.01 | 2 | 0 | 7 | 29.16 |
| [Load](test-evidence/k6/load-run.json) | 10 | 900 | 14.97 | 5 / 21 / 29.01 | 23 | 0 | 112 | 30.08 |
| [Stress](test-evidence/k6/stress-run.json) | 40 | 3,655 | 45.61 | 5 / 21 / 26 | 92 | 0 | 457 | 31.80 |
| [Soak, 3-minute check](test-evidence/k6/soak-run.json) | 6 | 999 | 5.55 | 5 / 21 / 26 | 25 | 0 | 125 | 30.20 |

All four runs passed the configured thresholds. Across 5,616 requests there were 142 expected shortages, zero unexpected conflicts, zero other failures and zero dropped iterations. Each run's PostgreSQL reconciliation matched accepted orders, inventory holds, movements and outbox counts. Reports include the SHA-256 hash of each original compressed stream. Raw data stays in the local `TestResults/k6/<run-id>/` directory.

**Soak coverage is partial.** The three-minute check ramped up for 15 seconds, held six VUs for 150 seconds and ramped down for 15 seconds. The default 30-minute schedule has not been run. This short check cannot establish sustained resource stability or expose slow leaks.

The 10-VU load plateau completed 600 requests in 30 seconds. Stress completed 1,600 requests during the 20-second peak. Aggregate p95 was 20 ms at the peak and again during the subsequent 10-VU hold. The test did not establish a saturation point. Stage windows group completed calls by timestamp relative to the first issued request and use one-second k6 VU samples. They approximate phase boundaries. Whole-run metrics include late completions.

## Recorded fixed-rate baseline

The [measured run](test-evidence/k6/mixed.json) issued and completed all 1,200 scheduled requests in 60.001 seconds. HTTP outcomes were 1,020 successful reads and 180 creates. No iterations dropped, no response checks failed and all local thresholds passed. These numbers exclude [warm-up](test-evidence/k6/warmup.json).

| Operation | Requests | Requests/s | p50 ms | p95 ms | p99 ms | Errors |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Product detail | 300 | 5.00 | 4 | 6 | 7.01 | 0 |
| Inventory | 480 | 8.00 | 5 | 6 | 8.21 | 0 |
| Order creation | 180 | 3.00 | 20 | 30 | 35.21 | 0 |
| Order listing | 240 | 4.00 | 6 | 9 | 11.61 | 0 |
| All requests | 1,200 | 20.00 | 5 | 22 | 28 | 0 |

[PostgreSQL reconciliation](test-evidence/k6/mixed-database.json) found 195 pending orders including warm-up, 195 idempotency rows, 390 new reservations, 390 movements and 195 outbox rows. Every balance matched held quantities. Recomputing percentiles from the [raw points](test-evidence/k6/mixed.ndjson.gz) matched all five groups. The [metric summary](test-evidence/k6/mixed-metrics.json) records threshold verdicts. The [environment manifest](test-evidence/k6/environment.json) records a working tree with uncommitted changes and hashes for the workload. This is one local sample at a fixed offered rate. It does not establish capacity or deployment acceptance.

## Run from the repository root

Use PowerShell 7, Git, the .NET SDK in [global.json](../global.json), a local Docker engine with Linux containers, and native [Grafana k6 v1.6.1](https://github.com/grafana/k6/releases/tag/v1.6.1). Use the release checksums before running a downloaded binary. The Windows x64 ZIP SHA-256 is `6a6c029bd98cdbe245dbc7305755783d45a31a01a75d4377533f8d88021685dc`. Put k6 on PATH or pass `-K6` with the executable path. Node 24 is only needed for the workload contract tests. Allow NuGet and Docker image downloads on first run. Leave `RETAILFLOW_TEST_POSTGRES` and `RETAILFLOW_TEST_RABBITMQ` unset.

```powershell
node --test tests/load/workload.test.mjs
pwsh -NoProfile -File scripts/k6.ps1 -Profile smoke
pwsh -NoProfile -File scripts/k6.ps1 -Profile load
pwsh -NoProfile -File scripts/k6.ps1 -Profile stress
pwsh -NoProfile -File scripts/k6.ps1 -Profile soak
# Short wiring check of the soak schedule
pwsh -NoProfile -File scripts/k6.ps1 -Profile soak -SoakMinutes 3
pwsh -NoProfile -File scripts/k6.ps1 -Profile mixed
# Optional 10-minute local rehearsal of the release mix
pwsh -NoProfile -File scripts/k6.ps1 -Profile perf01
```

Use one invocation at a time on an otherwise idle machine. Run the same commands on a dedicated CI agent and retain its `TestResults/k6/<run-id>/` directory even on failure. A threshold breach, failed setup or failed database check returns a nonzero exit. Compare repeats separately on the same host and configuration. Avoid using a shared pull-request runner as a performance gate.

## Virtual-user profiles

Each of these four profiles starts with one virtual user (VU) on a freshly seeded instance. Users execute one request at a time. Ramps are linear. The interval is the minimum time between request starts per user. A late response delays the next request. The generator never tries to make up missed work. These runs include cold requests and do not use the fixed-rate warm-up.

| Profile | Ramp, hold and recovery schedule | Duration | Minimum interval | Approximate peak offered rate |
| --- | --- | ---: | ---: | ---: |
| Smoke | Reach 2 VUs in 4 s, hold 8 s, drain in 3 s | 15 s | 400 ms | 5/s |
| Load | Reach 5 in 10 s, 10 in another 10 s, hold 30 s, drain in 10 s | 60 s | 500 ms | 20/s |
| Stress | Reach 10 in 10 s, 20 in another 10 s, 40 in another 15 s, hold 20 s, return to 10 over 10 s, hold 10 s, drain in 5 s | 80 s | 500 ms | 80/s |
| Soak | Reach 6 in 30 s, hold 29 min, drain in 30 s | 30 min | 1 s | 6/s |

Use `-SoakMinutes` only with soak. The accepted range is 1–45 whole minutes. Each transition takes the smaller of 30 seconds and five seconds per configured minute. Keep the default duration for comparable soak runs. For stress, compare the initial and recovery periods in the timestamped raw metrics. The peak is a bounded local probe. It does not establish a maximum sustainable rate.

The [schedule](../tests/load/workload.mjs) uses the global iteration index across VUs. Each 40-request cycle has ten product reads, sixteen inventory reads, eight order lists, five valid creates and one shortage attempt. A final partial cycle changes the observed mix slightly. The shortage cart requests 1,001 units on its second line against 1,000 physical units. Its key namespace is distinct from successful carts.

### Classifying outcomes

Only a `shortage` operation receiving HTTP 409 with ProblemDetails status 409, code `insufficient-stock` and type `/api/v1/problems/insufficient-stock` increments `expectedStockConflicts`. An ordinary create returning the same problem fails. Any other 409 increments `unexpectedConflicts` and counts as an error. Malformed bodies, unexpected success, authentication failures, 429, 5xx and transport failures count as errors. A failed request contributes once to `errors` even when several diagnostic counters describe it.

Use the custom `unexpected` rate and `errors` for acceptance. The native HTTP failure metric checks status only, so a wrong 409 body can pass that metric. The total HTTP 409 count must equal the sum of both conflict counters. Inspect the separate `shortage` latency series to keep rejected carts out of the successful-create timing.

All five operation categories must run. The runner requires at least one validated stock rejection, no unexpected 409s, no failed shortage checks, no dropped iterations and matching issued, HTTP and completed counts. Smoke requires zero errors and has no latency gate. Load, stress and soak require fewer than 1% unexpected failures and apply p95 limits of 300 ms to reads and 750 ms separately to ordinary creates and shortage attempts. A cumulative unexpected error rate of 5% or higher triggers early abort when evaluated after the first ten seconds. A request times out after five seconds. k6 allows up to eight seconds during ramp-down and ten seconds at shutdown for in-flight iterations.

## Fixed-rate profiles

Each operation has an independent constant-arrival-rate scenario with one synchronous request per iteration. The [k6 script](../tests/load/baseline.js) preallocates two seconds of arrivals per scenario, allows up to five seconds of arrivals in VUs, sets a five-second request timeout and drains in-flight work for up to ten seconds. Slower responses occupy more VUs. No automatic application retries or redirects are allowed.

| Operation | Route under `/api/v1` | Mixed req/s | Mixed VUs initial / max | Expected HTTP | p95 ceiling |
| --- | --- | ---: | ---: | ---: | ---: |
| Product detail | `GET /stores/{storeId}/products/{productId}` | 5 (25%) | 10 / 25 | 200 | 300 ms |
| Inventory | `GET /stores/{storeId}/inventory/{productId}` | 8 (40%) | 16 / 40 | 200 | 300 ms |
| Order creation | `POST /orders` | 3 (15%) | 6 / 15 | 201 | 750 ms |
| Recent orders | `GET /orders?storeId=…&limit=25&sort=-createdAt` | 4 (20%) | 8 / 20 | 200 | 300 ms |

- **mixed** sends 1,200 requests over 60 seconds. Product and listing ceilings are proposed local regression thresholds. Inventory and creation use PERF-01 targets.
- **perf01** sends 9,600 inventory reads and 2,400 creates over 600 seconds. Inventory uses 32–80 VUs and creation uses 8–20 VUs.
- Each fixed-rate run starts with a separate five-second mixed warm-up. Its 100 requests include 15 creates. These orders remain in the same isolated database for the measured phase. Warm-up data has separate reports and no latency gate.
- Require the exact scheduled count for each operation, matching aggregate issued, completed and HTTP counts, zero dropped iterations, and fewer than 1% unexpected failures. A transport failure, timeout, unexpected HTTP status (including 409 or 429), invalid JSON or incorrect success body counts once. Warm-up also checks delivery and errors. Database invariants must hold regardless of HTTP error rate.

## Isolation, authentication and data

The [runner](../scripts/k6.ps1) builds the Release integration host with locked dependencies. [Testcontainers](../tests/RetailFlow.IntegrationTests/IsolatedApiEnvironment.cs) starts PostgreSQL 19.0 and Keycloak 26.8.4 on random loopback ports, applies migrations and runs one Kestrel instance. The runner accepts no target URL, database connection or external token. A fresh confidential client uses client credentials over certificate-pinned HTTPS. The service account has only Associate memberships for the ten fictional stores. API JWT validation, store permissions and the real order transactions run normally. The host checks anonymous rejection and authenticated access before starting k6.

The local child process receives one access token through its environment. All VUs share this store-scoped identity. The disposable realm issues a 20-minute token for ordinary runs. For soak, the token lifetime equals the chosen duration plus three minutes and the process deadline equals the duration plus two minutes. The client secret stays with the fixture. No login traffic is timed. Keep HTTP debug logging and environment dumps off. No development users, production data, Compose services or shared resets are needed.

The [transactional seed](../tests/load/seed.sql) creates 10 stores, 1,000 active SKUs with exact cent prices, 10,000 balances with 1,000 available units each, and 10,000 historical single-line orders (8,000 confirmed, 2,000 cancelled). History supplies list data and order events. Its opening balances are snapshots. It does not simulate historical broker deliveries, inventory movement logs or idempotency records. Each invocation gets a new database.

The [workload](../tests/load/workload.mjs) rotates stores and cycles products with a deterministic stride. One in five product and inventory lookups targets a popular subset of 20 SKUs. Lists request the most recent 25 rows for one store. Valid carts use two distinct SKUs and quantities of 1–3 and 1. The run ID, phase and operation index yield unique idempotency keys independent of VU scheduling. Success checks verify scope, SKU, stock arithmetic, sorted pages, reserved status, quantities, price snapshots and totals in cents.

After each phase [the host](../tests/RetailFlow.IntegrationTests/K6Environment.cs) compares cumulative HTTP 201 responses with PostgreSQL orders, idempotency records, reservation counts, movements and outbox rows. It reconciles every held quantity with pending lines and checks physical stock. Timeouts that committed unseen writes therefore fail reconciliation. Containers are disposed on exit.

## Reading results

Each run prints an output directory under `TestResults/k6/`. Keep the following files together.

| File | Contents |
| --- | --- |
| `environment.json` | UTC start, revision, dirty flag, workload hashes, versions, API replica count, CPU, memory and Docker settings |
| `seed-database.json` | Initial PostgreSQL database size in bytes, store, SKU, balance and order counts |
| `<phase>.json` | Issued, completed, dropped, throughput, errors, status buckets, expected and unexpected conflicts, profile settings and aggregate/per-operation latency. VU runs have a variable request count, so `scheduled` is null. |
| `<phase>-metrics.json` | k6 metrics including native HTTP duration, VUs and threshold verdicts |
| `<phase>.ndjson.gz` | Compressed raw metric points with method, operation, scenario, status and error classifications |
| `<phase>-database.json` | Final database size and cumulative PostgreSQL reconciliation including any warm-up |

Client p50, p95 and p99 use millisecond wall time immediately around the HTTP call, including connection setup and response transfer. Body validation runs afterward. Throughput is completed attempts divided by actual phase duration including late completions. The invalid-body count overlaps successful HTTP statuses. Inspect raw `error_count` points by reason to diagnose failures. Native `http_req_duration` has a different timing boundary.

The local generator and API share a machine and use loopback HTTP. PostgreSQL and Keycloak run in Docker. No Worker, RabbitMQ, Redis, external ingress or remote network is under load. The outbox accumulates locally. A [deployment acceptance run](testing-strategy.md#running-and-recording-the-strategy) still needs HTTPS, the Worker and broker, an isolated deployment, resource telemetry and the full ten-minute release workload. Local results cannot certify AC-09.
