# Order and Inventory reliability review

**Review date** December 12, 2026

The review traced stock receipts, corrections, reorder threshold updates, order creation and replay, confirmation, cancellation, expiry, and store-scoped reads. It followed the API policies, PostgreSQL transactions and constraints, and the Worker. The review found two defects and added PostgreSQL regressions for both.

## Verified defects

| Priority | Finding and impact | Repair and regression |
| --- | --- | --- |
| High | The expiry worker sampled a new cutoff on each page. If it skipped a locked order and newer orders kept filling each page, the cursor could keep advancing and the skipped order could hold stock indefinitely. | A sweep now keeps one PostgreSQL cutoff until its last page. Each expiry decision still uses the database clock after locking the order and inventory. The hosted regression locks the oldest order, advances the controlled clock between polls, then verifies the worker revisits the skipped order before processing newer deadlines. It also counts releases and outbox events. [Worker](../src/RetailFlow.Worker/OrderExpiryWorker.cs) · [Expiry tests](../tests/RetailFlow.IntegrationTests/OrderExpiryTests.cs) |
| Medium | A direct database writer could append a new item to an already committed reserved or cancelled order, leaving its recorded total inconsistent with its lines. It could also attach a missing reservation to a committed pending order without an atomic balance update. The HTTP API exposes no order-line or reservation edit route. | PostgreSQL records the creation transaction on each new order and requires new items and reservation links to be inserted in that transaction. Existing orders are sealed by the same checks. The regressions attempt both item inserts and the late reservation insert against real PostgreSQL. [Migration](../src/RetailFlow.Infrastructure/Persistence/Migrations/20261212230000_SealCommittedOrderChildren.cs) · [Persistence tests](../tests/RetailFlow.IntegrationTests/StockReservationPersistenceTests.cs) |

## Concurrency and authorization checks

| Failure mode | Protection reviewed |
| --- | --- |
| Overselling and lost stock updates | Creation reserves against the latest locked store/SKU row with `on_hand - reserved >= quantity`. Receipts and corrections lock the same row and validate against its committed quantities. Initial balance creation uses the composite primary key and re-reads the winning row. The new HTTP race queues a two-item order and a downward correction for the same last units, in both arrival orders. It checks that only one succeeds and a losing cart leaves no reservation on its earlier item. [HTTP race tests](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.OrderInventoryRace.cs) |
| Partial commits | Creation commits all balance changes, order items, reservations, movements, history, outbox, and the completed key together. Physical adjustments commit their balance, movement, and outbox event together. A terminal action commits its status, stock changes, history, and outbox together. Tests inject errors after intermediate writes and at commit. [Order rollback tests](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.OrderIntermediateRollback.cs) · [Inventory audit tests](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.InventoryAudit.cs) |
| Double release or conflicting transitions | Confirm, cancel, and expire lock the same order row. The winning transition checks the aggregate pending reservations under the affected balance locks. The database timestamp after those locks decides the exact boundary. An identical terminal replay adds no movement. Unique terminal movement and outbox indexes provide a second guard. [Closure strategy](order-closure-concurrency.md) |
| Duplicate order creation | The unique actor/operation/key claim and cart hash prevent duplicate committed orders. Equivalent retries use the original order, changed payloads conflict, and a rolled-back claim can be reused. A retry after uncertain commit must keep the same key. Retained legacy store bindings preserve their original replays. [Idempotency tests](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.OrderIdempotency.cs) |
| Deadlock and lock contention | Creation and closure acquire inventory locks in PostgreSQL UUID order. Parent locks serialize store deactivation and product changes with relevant writes. Order transactions limit lock waits to three seconds and individual statements to ten seconds. They retry only PostgreSQL-declared deadlocks and serialization aborts. [Transaction strategy](database.md#order-transaction-locks-timeouts-and-retries) |
| Cross-store authorization | The API resolves the local actor and scopes the requested store before commands and replays. ID-only order reads use current store visibility. Scoped child lookups and stock mutations bind both store and resource IDs. The test suite covers current memberships, disabled stores, Admin MFA, and valid IDs belonging to other stores. [HTTP matrix](api-integration-matrix.md#orders) |

## Remaining risks

| Priority | Risk | Follow-up |
| --- | --- | --- |
| High | A fresh HTTP receipt or correction is a new command. Retrying it after an ambiguous network response can apply the physical delta again. Internal database retries already check a stable movement ID within the original request. | Keep automatic HTTP retries disabled for adjustments. Reconcile movement history after an ambiguous outcome. Add persistent adjustment idempotency if clients require automatic retries. |
| Medium | A finite expiry sweep prevents the moving-cutoff starvation case. Persistent lock contention, worker downtime, or backlog can still delay release. Closure also sums pending reservations on the touched SKUs while holding their balance locks, so heavily contended SKUs can increase closure latency. | Measure oldest overdue age and backlog drain time. Verify the 60-second release target under representative bursts and concurrent workers. |
| Medium | Schema checks enforce row-level quantities, lifecycle shape, and immutable children. Privileged SQL can still edit balances or close an order without the complete movement and history bundle. An inconsistent aggregate causes closure to refuse changes and can keep the units held. | Limit runtime and operator privileges, run reconciliation for pending-order quantities versus `reserved`, and repair inconsistencies in an audited transaction. The new migration preserves historical rows as stored. |
| Medium | Authorization is evaluated per request. A permission change after an in-flight request passes its policy can overlap that request's commit. Store deactivation has an additional transaction-level lock and check. | The current contract applies local account and membership revocations to the next request. Add a transaction-level grant check if immediate revocation is required. |
| Medium | Manual inventory writes use the provider execution strategy and command timeout. Orders have explicit transaction-local time limits and an HTTP `503` mapping. Both can hold a request open under contention, with different latency and error behavior. | Track lock waits and transaction retry counts. Measure inventory latency under contention before choosing a shorter timeout and a consistent retry response. |

The review covers local PostgreSQL and application behavior. Production latency, database failover, and broker delivery were outside this verification.

## Reproduce the checks

The integration tests create and migrate disposable databases. Use the default PostgreSQL Testcontainers fixture or set `RETAILFLOW_TEST_POSTGRES` to a disposable local PostgreSQL server. [Integration database setup](ef-core.md#postgresql-tests)

```powershell
dotnet build RetailFlow.slnx -c Release
dotnet test tests/RetailFlow.UnitTests/RetailFlow.UnitTests.csproj -c Release --no-build --no-restore
$scope = 'FullyQualifiedName~Order|FullyQualifiedName~Inventory|FullyQualifiedName~StockReservationPersistenceTests|FullyQualifiedName~IdempotencyPersistenceTests|FullyQualifiedName~SchemaIntegrityTests|FullyQualifiedName~PostgreSqlSchemaTests|FullyQualifiedName~StoreLifecycleTests|FullyQualifiedName~ProductApiTests|FullyQualifiedName~AccessPolicyTests.Contract'
dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj -c Release --no-build --no-restore --filter $scope
```

## Test evidence

The review used .NET SDK 10.0.404 and a disposable native PostgreSQL 19.0 instance. The Release build completed with zero warnings and the source whitespace check passed. All 91 unit tests passed.

Before the fixes, PostgreSQL accepted both extra-item inserts and the late reservation link. The expiry regression reproduced a newer order closing before the previously skipped order. With both fixes applied, all six new cases passed, including the two lock orderings of the HTTP stock race. The local reports are under `TestResults/order-reliability-review`.

The broader review filter ran 260 integration cases in 8 minutes 54 seconds, with zero failures and zero skips. The reservation stress tests submitted 240 carts per scenario with a concurrency limit of 32. Each scenario exhausted its bottleneck SKU and reconciled the final balances to the committed reservations.

| Cart mix | Committed | Rejected for stock |
| --- | ---: | ---: |
| Single SKU | 37 | 203 |
| Mixed items and quantities | 15 | 225 |
| Same items in reverse input order | 31 | 209 |
