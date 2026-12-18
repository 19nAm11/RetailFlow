# Order reservation contention

Each integration case uses a fresh migrated PostgreSQL database, one active store, one ordering account, and 240 competing order submissions with distinct idempotency keys. An existing order reserves four units of each stocked SKU before the workload starts. Every SKU starts with a reorder threshold of two. The tests use the production order-creation command under `READ COMMITTED` and keep up to 32 transactions in flight through a connection pool dedicated to the test database. A separate transaction locks the inventory rows until `pg_stat_activity` shows all 32 contenders waiting on their first inventory write.

## Test configuration

| Scenario | On hand | Available after the existing hold | Submitted carts |
| --- | --- | --- | --- |
| Single SKU | A 41 | A 37 | 240 carts with A × 1 |
| Mixed SKUs | A 70, B 70, C 35 | A 66, B 66, C 31 | 60 each of A × 2 and C × 1, B × 3 and C × 2, A × 1 and B × 1 and C × 3, A × 3 and B × 2 and C × 4 |
| Reversed carts | A 70, B 70, C 35 | A 66, B 66, C 31 | 120 carts in A × 1, B × 2, C × 1 order and 120 in C × 1, B × 2, A × 1 order |

The mixed case requests 360 units each of A and B and 600 units of C. The service sorts cart lines by product ID and attempts C last. Every mixed cart touches A or B before C, and A and B have capacity for every order that fits C plus the next attempted line. This makes insufficient stock on C exercise rollback of earlier stock updates.

The reversed case initially locks only A. After PostgreSQL reports 32 blocked updates, the test acquires B and C with `NOWAIT` before releasing A. This proves the entire waiting group reaches A before taking a later inventory lock, even for inputs submitted in reverse order.

## Assertions

- Each successful submission has the requested order lines, a completed idempotency record, one `order.reserved` event, and one reservation and movement per line. All failed submissions report insufficient stock on the bottleneck SKU. Exact counts and matching keys, order IDs, and correlation IDs account for every committed record.
- Each balance retains its original on-hand quantity and reorder threshold. Reserved stock equals the sum of committed reservations. Available stock equals on-hand minus reserved, and every balance satisfies `0 <= reserved <= on_hand`.
- Each SKU's committed movement history forms a continuous sequence of reserved quantities from zero to the final balance. The bottleneck ends with zero available units in both cases.

## Single- and mixed-SKU baseline results

Three runs used disposable PostgreSQL 19.0 and .NET SDK 10.0.404. All six cases observed 32 blocked transactions at the start. The table gives stock as on-hand / reserved / available, including the four pre-reserved units per SKU. The submission counts exclude the existing order.

| Run | Scenario | Committed | Insufficient stock | SKU A | SKU B | SKU C |
| --- | --- | ---: | ---: | --- | --- | --- |
| 1 | Single | 37 | 203 | 41 / 41 / 0 | | |
| 1 | Mixed | 16 | 224 | 70 / 13 / 57 | 70 / 42 / 28 | 35 / 35 / 0 |
| 2 | Single | 37 | 203 | 41 / 41 / 0 | | |
| 2 | Mixed | 15 | 225 | 70 / 12 / 58 | 70 / 40 / 30 | 35 / 35 / 0 |
| 3 | Single | 37 | 203 | 41 / 41 / 0 | | |
| 3 | Mixed | 14 | 226 | 70 / 11 / 59 | 70 / 38 / 32 | 35 / 35 / 0 |
| **Total** | | **156** | **1,284** | | | |

All 1,440 submissions had the expected committed or insufficient-stock outcome. SKU A caused all shortages in the single case and SKU C caused all shortages in the mixed case. Every rejected submission left zero committed effects.

The first local attempt ended with PostgreSQL `53300` because cluster initialization selected a limit of 20 connections. The measured runs used 64 connections and kept the workload and assertions unchanged.

The Release build, whitespace check, 91 unit tests, and 39 related PostgreSQL persistence tests also passed. The persistence tests cover reservation atomicity and direct rejection of invalid inventory quantities.

## Reversed-cart results with bounded retries

Three runs against PostgreSQL 19.0 with `max_connections=64` submitted 720 carts in total, split evenly between forward and reversed item order. In each run all 32 active contenders waited on A while B and C remained lockable. Each run committed 31 carts and rejected 209 for insufficient stock on C. All inventory, idempotency, movement, and outbox assertions passed. The single- and mixed-SKU cases also passed in each run. PostgreSQL logged zero detected deadlocks during the stress runs. [Order transaction retry rules](database.md#order-transaction-locks-timeouts-and-retries)

| Run | Committed | Insufficient stock | A on hand / reserved / available | B on hand / reserved / available | C on hand / reserved / available |
| --- | ---: | ---: | --- | --- | --- |
| 1 | 31 | 209 | 70 / 35 / 35 | 70 / 66 / 4 | 35 / 35 / 0 |
| 2 | 31 | 209 | 70 / 35 / 35 | 70 / 66 / 4 | 35 / 35 / 0 |
| 3 | 31 | 209 | 70 / 35 / 35 | 70 / 66 / 4 | 35 / 35 / 0 |

Seven PostgreSQL fault cases passed. A single deadlock or serialization error retried successfully, recurrent deadlocks stopped after three attempts, and lock or statement timeouts returned after one attempt. After an injected lost acknowledgment the original create call failed, and replaying its key returned the committed order.

The Release build, 91 unit tests, and 58 related PostgreSQL integration tests passed. The latter cover pricing, idempotency, the expiry boundary, and cross-store isolation.

## Reproduce

From the repository root, run with Docker and Testcontainers. The fixture also accepts `RETAILFLOW_TEST_POSTGRES` pointing to a disposable PostgreSQL instance that permits creating and dropping test databases. Allow 32 workload connections plus the fixture, lock, and observation sessions. The local run used `max_connections=64`.

```powershell
dotnet build RetailFlow.slnx -c Release
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
for ($run = 1; $run -le 3; $run++) {
    dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj -c Release --no-build --no-restore --filter 'FullyQualifiedName~OrderReservationContentionTests' --logger "trx;LogFileName=run-$run.trx" --results-directory TestResults/order-reservation-contention
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
```

Each TRX file records the verified number of blocked transactions, accepted and rejected submissions, the failure SKU, and the final on-hand, reserved, and available quantities per SKU. [Integration tests](../tests/RetailFlow.IntegrationTests/OrderReservationContentionTests.cs)
