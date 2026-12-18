# Inventory module completion review

**Status — Complete for the reviewed Inventory scope.** The review reproduced and fixed one threshold retry race. The full test suite passed.

Raw TRX files and query plans remain local under `TestResults/`. See the [inventory review tests](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.InventoryReview.cs) and [concurrency tests](../tests/RetailFlow.IntegrationTests/InventoryApplicationTests.Concurrency.cs) for repeatable checks.

## Scope

The review covered Inventory's HTTP endpoints, store permissions, business rules, PostgreSQL transactions and query paths, and integration tests. It assessed the Inventory module independently of the order workflow, deployment, and release load tests.

## Verified defect and fix

A lost reorder-threshold commit acknowledgment could cause an old request to overwrite a newer one. The before-fix PostgreSQL run committed threshold `5`, committed threshold `7` through a second writer, then reproduced the first request's automatic retry writing `5` again. The regression expected `7` and observed `5`.

Threshold recovery now checks the current value under the balance lock. A matching threshold returns success. A different value preserves the current threshold and returns `409 inventory-update-conflict`. An explicit PostgreSQL serialization or deadlock abort still permits a fresh attempt. The intended response to an uncertain commit is part of the Inventory API contract. [API contract](api-contract.md#reorder-thresholds-and-low-stock)

## Review coverage

| Area | Evidence |
| --- | --- |
| Concurrent writes | Receipts and corrections acquire the store and balance locks under `READ COMMITTED`. Tests cover competing initial receipts, mixed signed deltas, last-unit reductions, commit rollback, and recovery after lost acknowledgments. The audit reconciliation test matches each committed adjustment to its movement and outbox event. |
| Authorization | Store inventory, stock detail and its alias, and low stock require `StoreRead`. Both movement reads require `InventoryAuditRead`. Adjustments and threshold updates require `InventoryWrite` at the selected active store. Tests exercise cross-store access, disabled stores, Viewer and Associate restrictions, and Admin writes without a Manager assignment. The review adds revocation checks for all three Inventory list cursors using the same token. |
| Quantity semantics | Receipts add stock, corrections use signed deltas, and both preserve reserved units. The application evaluates the delta on the locked balance and PostgreSQL enforces `0 <= reserved <= on_hand`. Low stock includes equality with the threshold. Missing inventory for a known product returns zero quantities and a null threshold and timestamp. Tests cover zero thresholds, reservation-driven availability, overflow, and below-reserved rejection. |
| History | Movement records retain the before and after quantities, actor, reason, and correlation ID. The balance, movement, and outbox event commit together. Reconciliation starts from a known opening balance and accounts for legacy movements that lack event or order links. [Reconciliation limits](database.md#reconciling-physical-stock-adjustments) |

## Query and response evidence

The PostgreSQL integration test counted SQL statements across complete HTTP requests, including authorization. Each list ran one data query with `LIMIT pageSize + 1` for both page sizes. The test followed the 100-item cursor and received one remaining item. It then revoked membership and confirmed that the same token and cursors returned `403`. Stock detail, its alias, and movement detail each executed two SQL statements.

| List | SQL statements at 1 and 100 items | UTF-8 bytes at 1 item | UTF-8 bytes at 100 items |
| --- | ---: | ---: | ---: |
| Store inventory | 2 and 2 | 2,925 | 82,722 |
| Low stock | 3 and 3 | 1,804 | 81,601 |
| Movement history | 3 and 3 | 2,716 | 213,985 |

The byte counts describe an uncompressed sample with 200-character product names, 64-character SKUs, and 500-character receipt reasons. Actual bytes vary with encoding, escaping, and record contents. Inventory pages default to 25 items and allow up to 100. Movement history was the largest response in the sample. The 64 KiB limit applies to request bodies.

Representative `EXPLAIN (ANALYZE, BUFFERS)` queries ran on PostgreSQL 19.0 with 10 stores, 1,000 products, 10,000 balances, and 50,000 synthetic movements. The plans used existing indexes for point lookups and both history patterns. Low-stock filtering processed 1,000 balances for the requested store. Substring search examined the 1,000-product catalog and used the balance primary key for the match. The one-pass timings describe local server execution. The observed work and timings did not justify a new index for this fixture.

| Representative query | Plan evidence | Execution time |
| --- | --- | ---: |
| Balance by store and product | `pk_products` and `pk_inventory` index scans | 0.102 ms |
| Store movement history | `ix_inventory_movements_store_history` ordered scan returned the 101 requested candidates | 4.117 ms |
| Store/product movement history | `ix_inventory_movements_balance_history` bitmap lookup and five-row sort | 0.593 ms |
| Low stock | `pk_inventory` store-range lookup filtered 1,000 rows to 78 | 3.377 ms |
| Literal substring | Product scan matched one row and joined through `pk_inventory` | 0.524 ms |

## Verification

The Release build, source and test whitespace verification, and all 16 focused PostgreSQL tests passed. The focused run confirmed both threshold recovery outcomes and successful retry after an explicit PostgreSQL rollback at commit. Windows permissions blocked NuGet advisory retrieval during the build.

The full suite passed with **240 PostgreSQL integration tests and 75 unit tests**, with zero failures or skips.

```powershell
dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj --configuration Release --filter 'FullyQualifiedName~ThresholdRecoveryPreservesASecondWriter|FullyQualifiedName~ThresholdWriteRetriesAfterPostgreSql|FullyQualifiedName~InventoryReadPagesKeepConstantQueryCounts'
```

The review used a disposable local PostgreSQL 19.0 instance and the repository's per-test database fixture. [PostgreSQL test setup](ef-core.md#postgresql-tests)

## Remaining verification

The local query review measures SQL statements and response bytes. Production latency depends on data distribution, contention, and deployment resources. The release workload in `PERF-01`, including order creation and the deployment's PostgreSQL connection configuration, needs a separate run. [Release workload](non-functional-requirements.md#initial-workload-assumptions)

Future order writers must participate in the same balance locking protocol before making quantity decisions. Inventory tests cover the current write paths. The order workflow still owns the end-to-end reservation and correction race test. [Database concurrency ADR](adr/0003-database-level-concurrency-control.md#inventory-writes)
