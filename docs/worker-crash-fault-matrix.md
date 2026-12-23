# Worker crash recovery fault matrix

The four cases below use controlled hosted-service shutdown. A [separate fault suite](fault-injection.md) terminates a dispatcher child process after broker confirmation and verifies recovery after the actual 60-second lease. It also covers API termination and database connectivity loss.

Each test creates a fictional order through the PostgreSQL order creation use case. The order and its `order.reserved` outbox event commit together before the fault is triggered. The tests run the production outbox dispatcher, RabbitMQ publisher and consumer, and PostgreSQL deduplication code. A test-only consumer handler increments a counter inside the same transaction as its `ProcessedMessage` receipt. If a duplicate applied the effect again, the counter would increase a second time.

| Crash point | Expected state at interruption | Expected recovery |
| --- | --- | --- |
| After claiming the outbox row, before sending to RabbitMQ | The order and unpublished outbox row are committed. The claim is active. The audit queue has zero copies. | A replacement publisher reclaims the row after the lease deadline, sends one copy, and marks the original row published after confirmation. The consumer commits one receipt and one effect. |
| After RabbitMQ confirms publication, before the outbox row is marked published | The audit queue has one copy. The original outbox row still has an active claim and no publication timestamp. | A replacement publisher sends the same event ID again and marks the original row published. The consumer acknowledges both deliveries and commits one receipt and one effect. |
| During consumer processing, after the receipt and effect have been staged but before commit | The publisher has settled the outbox row. The consumer transaction rolls back, leaving zero visible receipts and effects. RabbitMQ returns the unsettled message to the queue. | The replacement consumer commits the receipt and effect from the redelivered original. A separately published copy with the same ID is acknowledged as a duplicate. |
| After the consumer commits, before it acknowledges the message | One receipt and one effect are already committed. RabbitMQ returns the unsettled message to the queue. | The replacement consumer acknowledges the redelivered original and a separately published duplicate. The receipt and effect totals stay at one. |

Every scenario verifies that the order remains reserved and the original event ID survives recovery. At the end the audit consumer has acknowledged the tested event delivery or deliveries, and the audit dead-letter queue is empty. A marker on a prefetch-one consumer establishes that RabbitMQ received the acknowledgements for the preceding copies.

## Observed results

The December 14, 2026 run used native Windows PostgreSQL 19.0, RabbitMQ 4.4.1 with Erlang 28.5.0.9, and .NET SDK 10.0.404. The Docker Desktop engine pipe denied access, so verification ran against disposable loopback services. All four crash cases passed with zero failures or skips. The Release build completed with zero warnings, and all 96 unit tests passed.

| Crash point | Observed state and recovery |
| --- | --- |
| Before publish | RabbitMQ ready count went from 0 to 1. The replacement settled the original outbox row on attempt 2. The delivery committed. |
| After broker confirmation | Ready count went from 1 to 2. The replacement settled the original outbox row on attempt 2. One delivery committed and one was deduplicated. |
| During consumer processing | Interrupting processing left 0 receipts and effects. RabbitMQ redelivered the original, which committed. The extra copy was deduplicated. |
| After consumer commit, before acknowledgement | Interrupting processing left 1 receipt and effect. Both the redelivered original and the extra copy were deduplicated. |

Every case finished with one receipt, one effect, zero pending copies of the tested event, and zero dead-lettered messages. A second run combined the four new cases with `OutboxWorkerTests` and `ProcessedMessageTests`. All 18 integration tests passed with zero failures or skips. Local evidence is under `TestResults/worker-crashes` in `worker-crashes.trx`, `worker-crashes-regression.trx`, and `unit.trx`.

## Reproduce

Run from the repository root with Docker running. The fixtures use a fresh PostgreSQL database per case and start a disposable RabbitMQ broker per case by default.

```powershell
dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj -c Release --filter 'FullyQualifiedName~WorkerCrashRecoveryTests' --logger 'trx;LogFileName=worker-crashes.trx' --results-directory TestResults/worker-crashes
```

For native services, supply `RETAILFLOW_TEST_POSTGRES` for a disposable PostgreSQL instance with database creation rights and `RETAILFLOW_TEST_RABBITMQ` for a dedicated, empty RabbitMQ virtual host with a name beginning `retailflow_test_`. Use a fresh virtual host per run and keep credentials outside the repository. The TRX output records the event ID, claim and publication state, queue depth, redelivery flag, and processing outcome for each scenario.

The test stops each hosted Worker at a checkpoint controlled by the test. It sets the abandoned PostgreSQL lease deadline to the current database time so the replacement Worker can reclaim the row immediately. These scenarios cover one interruption followed by recovery while retries are available. Repeated failures can exhaust the outbox or RabbitMQ retry budget. Quarantined rows and dead-lettered deliveries then require operator action. See [RabbitMQ retry and replay procedures](local-rabbitmq.md).
