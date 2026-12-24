# RabbitMQ outage recovery test

Run this test from the repository root with Docker Desktop running Linux containers. The default test fixtures create a disposable PostgreSQL 19.0 database and a RabbitMQ 4.4.2 broker. The test stops and starts the RabbitMQ application inside the fixture with `rabbitmqctl stop_app` and `rabbitmqctl start_app`, preserving the broker data and endpoint. It uses a PostgreSQL-backed API test host with a synthetic store associate and the production Worker messaging components. [RabbitMQ control commands](https://www.rabbitmq.com/docs/man/rabbitmqctl.8)

```powershell
dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj -c Release `
  --filter 'FullyQualifiedName~OrderCommitsWhileRabbitMqIsStoppedAndBothConsumersRecover' `
  --logger 'console;verbosity=detailed' `
  --logger 'trx;LogFileName=broker-outage.trx' `
  --results-directory TestResults/broker-outage
```

For a native Windows test fixture, set `RETAILFLOW_TEST_POSTGRES` to an isolated PostgreSQL instance with permission to create temporary test databases. Set `RETAILFLOW_TEST_RABBITMQ` to a dedicated loopback broker with a virtual host named `retailflow_test_<hex>`. Its node must be named `retailflow_test_<hex>@localhost` with the same suffix. Set `RETAILFLOW_TEST_RABBITMQ_CTL` to the full path of that installation's `rabbitmqctl.bat` and provide the fixture's Erlang control environment. The test stops the whole RabbitMQ application on that node, so use a broker reserved for this test.

## Assertions and evidence

Each phase emits one JSON line to xUnit output and the TRX file. The lines include UTC observation times and elapsed milliseconds.

| Phase | What the test checks |
| --- | --- |
| `broker_ready` | The audit and analytics subscriptions are active and the database starts with no orders or outbox events. |
| `broker_stopped` | A new AMQP connection fails after the broker stops. |
| `order_http_response` | The authenticated order request returns HTTP `201` during the outage. |
| `committed_while_stopped` | PostgreSQL contains one reserved order, its active reservations, and an unpublished `order.reserved` outbox event with the request's correlation ID. The consumer receipts and analytics projection are absent. |
| `outbox_waiting_for_retry` | A publication attempt records `broker_unavailable`, releases its claim, and schedules another attempt. The event is unpublished and remains eligible for retry. |
| `broker_restarted` | A fresh AMQP connection succeeds on the original endpoint. |
| `outage_projection_visible` | A PostgreSQL read sees the reservation projection. The log records elapsed time from the order response and from the first successful post-restart AMQP connection. |
| `outbox_published` | The Worker confirms publication on a later attempt and clears the failure and claim fields. |
| `consumers_recovered` | Audit and analytics each commit a receipt for the original event ID. Analytics projects the order as reserved with zero completed sales. Both queues report zero ready messages. |
| `healthy_projection_visible` | The order confirmation goes through the same Worker with the broker available. The log records the time from the confirmation response to the first observation of its projection, which is compared with the authoritative order and line total. |

The test lets the live Worker recover using its existing retry and reconnect behavior. It leaves the outbox retry schedule in place and uses a bounded wait for each observed transition. This scenario covers one order and one controlled outage.

## Observed run on December 14, 2026

The fault test passed using PostgreSQL 19.0 and RabbitMQ 4.4.1 on isolated Windows loopback listeners. The Docker API denied access in this test environment, so this run used the native fixture described above. The phase records are in `TestResults/broker-outage/broker-outage.trx`.

- Store ID `e8d79f11-4904-4450-a020-33b9818fddb0`
- Order ID `2d50f5a8-a4ce-4d17-8a9c-f2bb4c1dd031`
- Event ID `f8f7762b-ed42-45ca-9de8-dcaa0e20cfb3`
- Correlation ID `682ca594-fcb5-411e-9422-02ad88e8f958`

| Elapsed | Observed state |
| --- | --- |
| 1.097 s | One audit consumer and one analytics consumer were connected. No orders or outbox rows existed. |
| 4.754 s | The broker was stopped. The AMQP probe returned `BrokerUnreachableException` with an underlying `SocketException`. |
| 6.924 s | The order endpoint returned HTTP `201 Created`. |
| 7.497 s | PostgreSQL had one reserved order for USD 18.75, two active reservations for 2 and 3 units, and its original unpublished `order.reserved` event. Publication attempts, receipts, and projections were all zero. |
| 9.994 s | The first publish attempt recorded `broker_unavailable`. The event remained unpublished and unquarantined, and the Worker released the claim and scheduled a retry. |
| 12.755 s | The restarted broker accepted AMQP connections on the same endpoint. |
| 13.168 s | Publish attempt two had recorded `published_at`. The error, claim, and quarantine fields were empty. |
| 13.362 s | Audit and analytics had each committed a receipt for the original event. Analytics showed Reserved and USD 0.00 in completed sales. Both subscriptions were active and both queues had zero ready messages. |

PostgreSQL logged an initial migration-history lookup against the empty fixture database. RabbitMQ logged forced closure of both consumer connections during the stop and socket-abort diagnostics while some local connections closed. The first API fixture also logged a non-fatal Data Protection key-ring access error in the sandbox. The order write, confirmed retry, and both consumer writes succeeded in that run.

The repeat run passed with a test-local in-memory key repository, and the key-ring access error did not recur. The API returned `201` for order `d75bc159-202e-4c59-bdfa-0f1f1ba6676d` while AMQP was unreachable. Its event `f8f050fc-6237-43d5-b7dc-11e7ded7061d` was published on attempt two after one `broker_unavailable` failure. Both receipts were observed 1.189 seconds after the first successful post-restart AMQP probe. The repeat trace is in `TestResults/broker-outage/broker-outage-repeat.trx`.
