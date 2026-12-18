# Checkpoint F acceptance report

**Verification date** December 13, 2026 (America/New_York)

**Decision** PASS

This report covers Checkpoint F (P059–P081), the current Order and Inventory implementation, its PostgreSQL schema, and the concurrency gate before Checkpoint G.

## Test environment and configuration

| Setting | Verification configuration |
| --- | --- |
| Host | Windows x64, build 26300, 16 logical processors, .NET SDK 10.0.404, shared runtime 10.0.15 |
| Database | PostgreSQL 19.0 on loopback in a disposable SCRAM-authenticated cluster with `max_connections=64`. The fixture creates a new database and applies all migrations per case. Docker Desktop's Linux engine pipe was unavailable. |
| HTTP | ASP.NET Core `WebApplicationFactory` and TestServer run the actual API in Production mode. Signed fictional OIDC tokens exercise the JWT middleware and local store membership policy. The fixture supplies OIDC metadata through its test backchannel. |
| Burst | A common start gate releases all 500 HTTP submissions. PostgreSQL work uses a shared Npgsql pool of up to 32 connections for this case. Each submission uses one initial request and one distinct key. |
| Isolated data | One fictional store, one Associate, one active SKU, and one inventory balance of 100 units with zero reserved. Each request asks for one unit of that SKU. |
| Concurrent workers | The acceptance fixture runs the API host only. No confirm, cancel, or expiry actions take place during the burst. |

## Implementation and schema review

| Area | Verified design and relevant source |
| --- | --- |
| Creation and multi-item rollback | A `READ COMMITTED` transaction claims the key, checks store and product eligibility under shared parent locks, and reserves each store/SKU using a conditional `UPDATE`. The predicate is `on_hand - reserved >= quantity`. Item prices come from the locked catalog snapshot. Earlier lines roll back when a later line fails. [Order creation](../src/RetailFlow.Infrastructure/Persistence/PostgresOrderCreation.cs) · [Conditional update](../src/RetailFlow.Infrastructure/Persistence/PostgresInventoryReservation.cs) |
| Inventory corrections | Receipts, corrections, and thresholds take the same store/SKU balance lock as reservation commands. Physical writes store the new balance, movement, and outbox envelope together. PostgreSQL checks `0 <= reserved <= on_hand`. [Inventory persistence](../src/RetailFlow.Infrastructure/Persistence/PostgresInventoryPersistence.cs) · [Balance mapping](../src/RetailFlow.Infrastructure/Persistence/Configurations/InventoryBalanceConfiguration.cs) |
| Idempotency | The actor, operation, and key form a unique claim for new orders. The store and canonical cart determine whether a committed request can replay. The claim, response reference, and all business rows commit together. A failed transaction leaves the key available. [Executor](../src/RetailFlow.Infrastructure/Persistence/IdempotencyExecutor.cs) |
| Confirmation, cancellation, and expiry | A row lock serializes closure per order. The caller locks balances in PostgreSQL UUID order and checks the database time after lock waits. Confirmation reduces on-hand and reserved together. Cancellation and expiry reduce only reserved. Repeating the successful transition has no new stock effect. The worker uses a fixed scan cutoff per sweep and can expire orders belonging to disabled stores. [Closure](../src/RetailFlow.Infrastructure/Persistence/PostgresOrderClosure.cs) · [Worker](../src/RetailFlow.Worker/OrderExpiryWorker.cs) |
| Reservation and ledger state | PostgreSQL stores the active reservation state as `pending` on the order. `StockReservation.State` derives from that status and its composite foreign keys bind the original line and its store/SKU inventory. The order creation transaction fixes the child rows. Business history and technical outbox commit alongside stock and are persisted independently. [Order mapping](../src/RetailFlow.Infrastructure/Persistence/Configurations/OrderConfiguration.cs) · [Order history](../src/RetailFlow.Infrastructure/Persistence/Entities/OrderEvent.cs) · [Database schema](database.md) |
| Isolation and deadlocks | Create and closure take balances in the same UUID order. The order strategy limits lock waits to three seconds and individual statements to ten seconds. It retries PostgreSQL-declared deadlock and serialization aborts. An ambiguous create commit is recovered by resubmitting the original key. [Order transaction strategy](../src/RetailFlow.Infrastructure/Persistence/OrderTransactionStrategy.cs) |
| Authentication and authorization | The API resolves the validated issuer and subject to an enabled local account, checks the required store grant, and passes only the authorized store and actor to mutations. Order lookup by ID conceals inaccessible orders. Store-scoped routes constrain both their parent and child IDs. [API policies](authorization.md) · [Authorization handler](../src/RetailFlow.Api/Authentication/ApplicationAuthorization.cs) · [Order endpoints](../src/RetailFlow.Api/Orders/OrderEndpoints.cs) |

## Database reconciliation method

The acceptance test issues SQL against the isolated PostgreSQL database after every HTTP attempt has ended. It counts all scenario rows and joins each order to its exact item, reservation, business event, outbox envelope, movement, and completed idempotency record. Both sets must match on the successful HTTP keys, order IDs, and correlation IDs. The movement chain must keep on-hand at 100 and advance reserved stock by exactly one at each step. The query verifies the outbox payload and pending status, and compares the count of duplicate actor/operation/key groups with zero. An unexpected status, malformed response, timeout, or transport error gets its own classification. [Acceptance test](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.CheckpointFAcceptance.cs)

## Observed acceptance results

| Metric | Expected | First run | Race-suite repeat | Patched-package run |
| --- | ---: | ---: | ---: | ---: |
| HTTP requests with responses | 500 | 500 | 500 | 500 |
| `201 Created` | 100 | 100 | 100 | 100 |
| `409 insufficient-stock` | 400 | 400 | 400 | 400 |
| Unexpected HTTP, timeout, or transport outcomes | 0 | 0 | 0 | 0 |
| Units oversold | 0 | 0 | 0 | 0 |
| Final on-hand / reserved / available | 100 / 100 / 0 | 100 / 100 / 0 | 100 / 100 / 0 | 100 / 100 / 0 |
| Invalid inventory balances | 0 | 0 | 0 | 0 |
| Orders / items / stock reservations | 100 each | 100 each | 100 each | 100 each |
| Business history / outbox envelopes / reserve movements | 100 each | 100 each | 100 each | 100 each |
| Completed keys / duplicate key groups | 100 / 0 | 100 / 0 | 100 / 0 | 100 / 0 |
| Fully matched SQL joins keyed to successful HTTP responses | 100 | 100 | 100 | 100 |
| HTTP burst duration | — | 3,677 ms | 2,304 ms | 3,971 ms |

Durations span the release of the start gate through capture of all outcomes in the local in-process harness. Both full suites repeated the burst in separate databases and matched every row of the expected results. Those additional bursts took 2,903 ms and 3,025 ms. All five runs completed all 500 requests and reconciled independently. In every run the 400 rejected keys left no committed order, item, reservation, history, movement, outbox, or key effects.

## Additional concurrency verification

The dedicated race selection passed all 34 cases. Each confirm-versus-cancel run uses an isolated database and a PostgreSQL lock barrier to queue both HTTP actions. The race selection completed 50 contests. Confirmation won 24, and cancellation won 26. Both commands won all ten orderings that deliberately queued them first. The other 30 produced 14 confirmation wins and 16 cancellation wins.

The two full suites repeated these cases for 150 total confirmation-versus-cancellation contests. Confirmation won 78 and cancellation won 72. Every contest had one terminal transition and one set of stock effects. The final full suite also ran three 240-cart stress cases at up to 32 concurrent database transactions. The single-SKU, mixed, and reversed multi-item cases committed 37, 14, and 31 new orders respectively and reconciled every winning cart to PostgreSQL balances.

| Scenario | Verification |
| --- | --- |
| Multiple products | Successful multi-item commit, reversed input order, insufficient or missing stock on a later line, and rollback of earlier reserved quantities |
| Multiple stores | Reservations and fulfillment apply to independent inventory rows even when both stores sell the same SKU |
| Repeated confirmation and cancellation | Concurrent identical actions commit one set of stock effects and one terminal event |
| Manual closure versus expiry | Both winners tested using real locks, plus a controlled clock that reaches the deadline while confirmation waits |
| Same idempotency key | Ten concurrent submissions, equivalent and conflicting bodies, and takeover after the initial transaction fails |
| Injected write failures | All nine combinations of three order actions and three intermediate checkpoints preserve the committed database snapshot |
| Order reservation versus physical correction | The first writer wins in both queue orderings. A losing two-item order releases its earlier uncommitted hold. |
| Deadlock, serialization, and lock timeout | Both full suites passed the PostgreSQL fault-injection cases for `40P01` and `40001`, retry exhaustion, and lock timeout rollback. The deadlock retry during confirmation applies stock once. |

## Automated test evidence

| Run | Passed | Failed | Skipped | Local report under `TestResults/checkpoint-f` |
| --- | ---: | ---: | ---: | --- |
| First dedicated acceptance run | 1 | 0 | 0 | `acceptance.trx` |
| Repeated race selection | 34 | 0 | 0 | `races.trx` |
| Full integration suite before dependency repair | 404 | 0 | 0 | `checkpoint-f-full_net10.0_20261213012738.trx` |
| Full unit suite before dependency repair | 91 | 0 | 0 | `checkpoint-f-full_net10.0_20261213012741.trx` |
| Dedicated acceptance after dependency repair | 1 | 0 | 0 | `acceptance-patched.trx` |
| Full integration suite after dependency repair | 404 | 0 | 0 | `checkpoint-f-patched_net10.0_20261213012738.trx` |
| Full unit suite after dependency repair | 91 | 0 | 0 | `checkpoint-f-patched_net10.0_20261213012741.trx` |

The patched build passed with zero warnings and the source whitespace check passed. VSTest reported that it used a private temporary artifacts directory. The listed TRX files were produced, and both disposable PostgreSQL clusters shut down and were removed.

## Verified problems and fixes

- NuGet reported `NU1903` for `Microsoft.Bcl.Cryptography` 10.0.2 in the JWT dependency graph of the API and HTTP tests. The API now explicitly references 10.0.16, and both lockfiles resolve that version. The audited locked restore with `NU1903` treated as an error and the Release build both passed. [Microsoft advisory](https://github.com/advisories/GHSA-jhxf-6qff-p2jg)
- This checkout already contained the fixed expiry sweep and the PostgreSQL guard that seals order items and reservation links at commit. Their regression tests are part of the current verification. [Prior reliability review](order-reliability-review.md)

The first restore command exited with code 1 without diagnostic output. Single-worker locked restore succeeded and initially reported five `NU1900` warnings because the default NuGet audit cache was unwritable. A workspace cache resolved those access warnings and exposed the two `NU1903` warnings. The initial Release build repeated the two advisory warnings. The patched Release build had zero warnings and zero errors.

## Remaining reliability risks

| Risk | Operational significance |
| --- | --- |
| Shared runtime security patch | The local host used .NET 10.0.15. The same advisory separately lists that shared runtime as affected. Use a patched host runtime before exposing RetailFlow to untrusted traffic. The repository package repair and the installed runtime are separate. [Microsoft advisory](https://github.com/advisories/GHSA-jhxf-6qff-p2jg) |
| Replaying physical stock adjustments | A fresh receipt or correction after a lost response can apply the delta again. Read the movement ledger to reconcile an uncertain result before resubmitting. The API's order-create idempotency key and the inventory service's internal transaction retry marker cover their respective scopes. |
| Expiry throughput and hot SKUs | A backlog, persistent lock contention, or worker downtime can delay release. The configured database timeouts can return `503` under heavier contention. Production throughput and expiry lag require deployment load testing. |
| Reconciliation after privileged SQL writes | Direct database writes can bypass the application transaction bundle. Closures fail closed if aggregate reservations disagree with the balance. Use scoped runtime database grants and reconcile pending holds against inventory. |
| Revocation during a request | A role or membership change can overlap a request that already passed authorization. The contract applies local revocations on the next request. Store deactivation also has a transaction-level check. |
| Deployment coverage | TestServer exercises the HTTP and authentication pipeline in-process. A deployed identity provider, reverse proxy behavior, broker delivery, and database failover need deployment verification. PostgreSQL outbox persistence is verified here. |

## Exact verification commands

The fixture uses Testcontainers when `RETAILFLOW_TEST_POSTGRES` is unset. The observed runs used a fresh local cluster initialized with `initdb -D $data -U retailflow_tests --pwfile=$passwordFile --auth=scram-sha-256 --encoding=UTF8 --locale=C --no-sync` and started with `pg_ctl -D $data -l $log -w -o "-p $port -h 127.0.0.1 -c max_connections=64" start`. The password, port, and database names were generated for the run. Set `RETAILFLOW_TEST_POSTGRES` to your disposable server's administrative connection string. [PostgreSQL fixture setup](ef-core.md#postgresql-tests)

```powershell
$tests = 'tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj'
$results = 'TestResults/checkpoint-f'
$acceptance = 'FullyQualifiedName~CheckpointFReservesExactly100Of500ConcurrentHttpOrders'
$races = 'FullyQualifiedName~CheckpointFReservesExactly100Of500ConcurrentHttpOrders|FullyQualifiedName~OrderCreationPersistenceTests|FullyQualifiedName~ConcurrentStoreOrdersForSameProduct|FullyQualifiedName~ConcurrentOrderConfirmations|FullyQualifiedName~ConcurrentOrderCancellations|FullyQualifiedName~ConfirmationAndCancellationRace|FullyQualifiedName~ManualClosureAndExpiryRace|FullyQualifiedName~TenConcurrentOrdersWithTheSameKey|FullyQualifiedName~IntermediateOrderWriteFailure|FullyQualifiedName~OrderTransactionRetry|FullyQualifiedName~OrderReservationAndPhysicalCorrection'

$env:NUGET_HTTP_CACHE_PATH = Join-Path (Resolve-Path 'tests/RetailFlow.IntegrationTests/obj').Path 'checkpoint-f-nuget-http-cache'
dotnet restore RetailFlow.slnx --locked-mode -m:1 --force
dotnet build RetailFlow.slnx -c Release --no-restore -m:1
dotnet format whitespace . --folder --verify-no-changes --include src tests
dotnet test $tests -c Release --no-build --no-restore --filter $acceptance --logger 'trx;LogFileName=acceptance.trx' --results-directory $results
dotnet test $tests -c Release --no-build --no-restore --filter $races --logger 'trx;LogFileName=races.trx' --results-directory $results
dotnet test RetailFlow.slnx -c Release --no-build --no-restore -m:1 --logger 'trx;LogFilePrefix=checkpoint-f-full' --results-directory $results
```

For the patched-package runs, the separate artifacts directory allowed the earlier tests to finish with their original binaries. The `checkpoint-f-crypto-probe` directory held a workspace-writable package cache populated from NuGet. A fresh local checkout can use the first block with its normal writable NuGet caches. The second block records the sandbox-specific cache and artifacts layout.

```powershell
$probe = (Resolve-Path 'tests/RetailFlow.IntegrationTests/obj/checkpoint-f-crypto-probe').Path
$env:NUGET_PACKAGES = Join-Path $probe 'packages'
$env:NUGET_HTTP_CACHE_PATH = Join-Path $probe 'http'
$out = (New-Item -ItemType Directory -Force -Path 'TestResults/checkpoint-f/patched-artifacts').FullName
$fallback = "-p:RestoreFallbackFolders=$HOME\.nuget\packages"
dotnet restore RetailFlow.slnx -m:1 --force-evaluate --artifacts-path $out $fallback
dotnet restore RetailFlow.slnx --locked-mode -m:1 --force --artifacts-path $out $fallback -p:WarningsAsErrors=NU1903
dotnet build RetailFlow.slnx -c Release --no-restore -m:1 --artifacts-path $out
dotnet test $tests -c Release --no-build --no-restore --artifacts-path $out --filter $acceptance --logger 'trx;LogFileName=acceptance-patched.trx' --results-directory $results
dotnet test RetailFlow.slnx -c Release --no-build --no-restore -m:1 --artifacts-path $out --logger 'trx;LogFilePrefix=checkpoint-f-patched' --results-directory $results
```

## Acceptance decision

**PASS.** The 500-request gate passed five times with the exact response distribution and zero overselling. PostgreSQL reconciled every committed order to its reservation, business event, outbox record, movement, and idempotency key. All required race and rollback scenarios passed, and the final full suite reported 495 passed, zero failed, and zero skipped. The shared-runtime security patch remains a deployment requirement.
