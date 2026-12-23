# Confirmation and cancellation concurrency

Confirmation and cancellation acquire the same order row lock with `SELECT ... FOR NO KEY UPDATE` in a PostgreSQL `READ COMMITTED` transaction. The first action locks the inventory rows in product ID order and commits the order status, inventory deltas, terminal movements, and outbox event together. The waiting action reads the committed terminal status and returns `409 order-state-conflict` before touching stock. [Database transactions](database.md#transactions-and-invariant-enforcement)

## Five terminal races

[TerminalOrderRacesCommitOneEffect](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.OrderTerminalRaces.cs) runs 12 fresh two-product orders per pairing in isolated migrated PostgreSQL databases. A fixed seed shuffles the schedule, varies cart line order and selects the decision time near the deadline. The TRX output records each round. Seeds reproduce the inputs and forced orderings. PostgreSQL can choose either winner in an unrestricted race.

| Contenders | Seed | Required result |
| --- | ---: | --- |
| Confirm and cancel | 4201 | One HTTP 200 and one 409 with `order-state-conflict` |
| Two confirmations | 4202 | Two identical HTTP 200 bodies, one stock consumption |
| Two cancellations | 4203 | Two identical HTTP 200 bodies, one release |
| Confirm and expire | 4204 | A timely confirmation consumes stock or expiry releases it once |
| Cancel and expire | 4205 | A single release attributed to the cancelling user or expiry worker |

Two authorized associates compete in each HTTP pair. Both requests wait on a real order lock. Four rounds queue each actor first and four allow either request to queue first. For duplicate actions the stored correlation must identify one contender and the stored actor must match that request.

Each expiry pair gives both contenders six turns holding the order lock before commit. The [commit gate](../tests/RetailFlow.IntegrationTests/OrderCommitGate.cs) pauses a transaction after its writes. Only the database clock query is substituted. A manual decision made before the deadline stays legal while expiry skips the locked row. After commit a stale expiry attempt sees an incompatible state. When the production expiry command decides at or after the deadline, the manual request waits on the lock and returns 409 after expiry commits. A repeated expiry must have no additional effect. Separate [hosted worker tests](../tests/RetailFlow.IntegrationTests/OrderExpiryTests.ManualClosureRace.cs) cover both actions waiting on inventory across the deadline, then losing to the worker on a later sweep.

After every race the test reconciles the persisted order, both reservation links, ordered history, actor, timestamps, correlation IDs and both outbox payloads. The [stock audit](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.StockInvariants.cs) independently tracks each SKU's physical and held units and reconciles every movement snapshot and event ID. Exactly one terminal event and one terminal movement per SKU must survive. These checks cover database commits. Broker delivery and worker scheduling latency require separate tests.

### Recorded results

The expanded Release run passed all 25 selected integration cases against PostgreSQL 19.0 in Testcontainers. All 60 seeded rounds committed one terminal transition. Confirm versus cancel produced five confirmations and seven cancellations. Each duplicate pairing committed its requested action once per order across 12 orders. Each expiry pairing produced six manual wins and six expirations. The forced schedules guarantee both outcomes for coverage. These counts do not estimate which action wins in production.

## Original confirmation and cancellation test

Each round creates a new, unexpired reserved order with quantities two and three across two products through the API. A third PostgreSQL transaction holds its order lock until `pg_stat_activity` shows both authenticated HTTP requests waiting. The unrestricted case alternates which request is dispatched first. In the two ordered cases, the test waits for one request to queue before sending the other. Each round exercises the real API, EF Core transactions, and PostgreSQL locks. [Integration test](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.OrderClosureRace.cs)

| Winning action | Expected committed effects |
| --- | --- |
| Confirm | `200` with a confirmed order. Both on-hand and reserved quantities decrease by the ordered units. Reservations become consumed. One `order.confirmed` event and two confirmation movements commit. |
| Cancel | `200` with a cancelled order. Reserved quantities decrease by the ordered units and on-hand quantities stay constant. Reservations become released. One `order.cancelled` event and two release movements commit. |

Every round checks that the losing action returns `409 order-state-conflict`, that terminal movements use the winner's correlation ID, and that another order's reservations remain active on the same products.

## Original confirmation and cancellation results

Five runs on December 10, 2026 used a disposable local PostgreSQL 19.0 instance. All 250 races committed exactly one legal transition and produced one `200` response and one `409 order-state-conflict` response. The persisted balances, reservations, movements, and terminal event matched the winner in every round.

| Run | Unrestricted confirmations | Unrestricted cancellations | Confirm queued first and won | Cancel queued first and won |
| --- | ---: | ---: | ---: | ---: |
| 1 | 17 | 13 | 10 | 10 |
| 2 | 12 | 18 | 10 | 10 |
| 3 | 19 | 11 | 10 | 10 |
| 4 | 11 | 19 | 10 | 10 |
| 5 | 13 | 17 | 10 | 10 |
| **Total** | **72** | **78** | **50** | **50** |

Confirmation won 122 races and cancellation won 128. Six related integration cases for duplicate terminal requests and Worker expiry also passed, along with all 91 unit tests. The Release build and whitespace check passed.

## Reproduce

From the repository root, run the tests with Docker and Testcontainers. The fixture also accepts `RETAILFLOW_TEST_POSTGRES` pointing to a disposable PostgreSQL instance with permission to create test databases. The fixture migrates and drops its own database for each test case.

```powershell
$race = 'FullyQualifiedName~TerminalOrderRaces|FullyQualifiedName~OrderExpiryTests|FullyQualifiedName~OrderEventHistoryMatchesCommittedTransitions|FullyQualifiedName~ConfirmationAndCancellationRace|FullyQualifiedName~ConcurrentOrderConfirmations|FullyQualifiedName~ConcurrentOrderCancellations'
dotnet build RetailFlow.slnx -c Release
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
for ($run = 1; $run -le 5; $run++) {
    dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj -c Release --no-build --no-restore --filter $race --logger "trx;LogFileName=race-$run.trx" --results-directory TestResults/order-closure-race
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
```

Each TRX report includes the seeded round details and the win counts for the three original confirmation and cancellation cases. A run passes only if every round has one committed transition with the expected database effects. The unrestricted case accepts either winner in each round.
