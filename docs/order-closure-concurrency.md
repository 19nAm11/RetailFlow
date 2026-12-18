# Confirmation and cancellation concurrency

Confirmation and cancellation acquire the same order row lock with `SELECT ... FOR NO KEY UPDATE` in a PostgreSQL `READ COMMITTED` transaction. The first action locks the inventory rows in product ID order and commits the order status, inventory deltas, terminal movements, and outbox event together. The waiting action reads the committed terminal status and returns `409 order-state-conflict` before touching stock. [Database transactions](database.md#transactions-and-invariant-enforcement)

## What the test checks

Each round creates a new, unexpired reserved order with quantities two and three across two products through the API. A third PostgreSQL transaction holds its order lock until `pg_stat_activity` shows both authenticated HTTP requests waiting. The unrestricted case alternates which request is dispatched first. In the two ordered cases, the test waits for one request to queue before sending the other. Each round exercises the real API, EF Core transactions, and PostgreSQL locks. [Integration test](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.OrderClosureRace.cs)

| Winning action | Expected committed effects |
| --- | --- |
| Confirm | `200` with a confirmed order. Both on-hand and reserved quantities decrease by the ordered units. Reservations become consumed. One `order.confirmed` event and two confirmation movements commit. |
| Cancel | `200` with a cancelled order. Reserved quantities decrease by the ordered units and on-hand quantities stay constant. Reservations become released. One `order.cancelled` event and two release movements commit. |

Every round checks that the losing action returns `409 order-state-conflict`, that terminal movements use the winner's correlation ID, and that another order's reservations remain active on the same products.

## Observed results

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
$race = 'FullyQualifiedName~ConfirmationAndCancellationRaceCommitsOneTransition'
dotnet build RetailFlow.slnx -c Release
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
for ($run = 1; $run -le 5; $run++) {
    dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj -c Release --no-build --no-restore --filter $race --logger "trx;LogFileName=race-$run.trx" --results-directory TestResults/order-closure-race
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
```

Each TRX report includes the confirmation and cancellation win counts for all three cases. A run passes only if every round has one committed transition with the expected database effects. The unrestricted case accepts either winner in each round.
