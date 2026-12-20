# I+23 backend regression record

Local run on 2026-12-20, working tree based on `5c8671f`, .NET SDK 10.0.404 on Windows. Docker Testcontainers used PostgreSQL 19.0 with no external database override. The fixture creates and migrates a new database for each scenario and removes that database afterward. Broker tests use their own RabbitMQ containers. No development business records were used for the burst.

```powershell
dotnet build RetailFlow.slnx -c Release --no-restore
dotnet test RetailFlow.slnx -c Release --no-build --no-restore -m:1 --logger 'console;verbosity=detailed' --logger 'trx;LogFilePrefix=checkpoint-i-plus' --results-directory .\TestResults\checkpoint-i-plus
```

Build succeeded with zero errors and zero warnings. The integration TRX ending `20261220182046.trx` had 486 passed results. The unit TRX ending `20261220182048.trx` had 96 passed results. No failed or skipped results. Raw TRX files stay in the ignored local results directory. Selected suites below overlap the overall totals.

| Area | Passing evidence from the integration run |
| --- | --- |
| Identity, roles and stores | JwtAuthenticationTests (15), UserProvisioningTests (9), ApplicationAccessPersistenceTests (11), StoreCreationTests (4), StoreLifecycleTests (5), StoreReadApiTests (6) |
| Catalog and inventory | ProductApiTests (23), ProductPersistenceTests (10), InventoryApplicationTests (17), InventoryMovementPersistenceTests (10), InventoryReservationPersistenceTests (10) |
| Multi-item orders and idempotency | OrderCreationPersistenceTests (7), OrderReservationContentionTests (3), IdempotencyPersistenceTests (7), StockReservationPersistenceTests (16). AccessPolicyTests includes rejected carts and intermediate transaction rollback. |
| Terminal transitions | ConcurrentOrderConfirmationsConsumeStockOnce, ConcurrentOrderCancellationsHaveOneTerminalEffect, ConfirmationAndCancellationRaceCommitsOneTransition, OrderExpiryTests (11) |
| Delivery and recovery | OutboxWorkerTests (10), ProcessedMessageTests (6), RabbitMqAuditConsumerTests (8), RabbitMqTopologyTests (1), WorkerCrashRecoveryTests (4), order serialization rollback |
| Analytics | OrderAnalyticsProjectionTests (14), SalesAnalyticsCalculationTests, daily UTC confirmation dates and empty dates, mixed-store denial |

## Reservation burst

[CheckpointFReservesExactly100Of500ConcurrentHttpOrders](../../tests/RetailFlow.IntegrationTests/AccessPolicyTests.CheckpointFAcceptance.cs) sends one unit per unique idempotency key through the production-mode ASP.NET Core TestServer. The 500 tasks share a start gate and a database pool of at most 32 connections. This tests correctness with contention. It does not measure deployed network throughput or imply 500 simultaneous database connections.

Observed test output with terminal wrapping removed.

```text
http requested=500 completed=500 responses=500 accepted=100 insufficient_stock=400 unexpected=0 elapsed_ms=1612
classification status=201 code= failure= count=100
classification status=409 code=insufficient-stock failure= count=400
postgres {"OnHand":100,"Reserved":100,"Available":0,"InvalidBalances":0,"Orders":100,"Items":100,"Reservations":100,"History":100,"Outbox":100,"Movements":100,"Keys":100,"DuplicateKeys":0} valid_matching_rows=100 oversold=0
```

**PASS.** Starting stock was 100 with zero held. SQL reconciled all 100 accepted order IDs, keys and correlation IDs to the related rows and checked the reserved sequence from 1 through 100. Physical stock stays at 100 until confirmation. Unpublished outbox entries are expected in this API-only scenario. Worker recovery and duplicate processing are tested separately. No new backend regression was observed.
