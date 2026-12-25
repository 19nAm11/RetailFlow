# Local RabbitMQ

The Compose `dev` profile runs `rabbitmq:4.4.2-management`. Both AMQP and the management UI are published on the host loopback address `127.0.0.1`. The `rabbitmq-data` volume and the stable hostname `retailflow-rabbitmq` keep broker state across container recreation. [RabbitMQ Docker image documentation](https://hub.docker.com/_/rabbitmq) · [Compose profiles](https://docs.docker.com/compose/how-tos/profiles/)

## Start the broker

Run these PowerShell commands from the repository root with Docker Desktop running Linux containers.

```powershell
if (-not (Test-Path -LiteralPath .env)) { Copy-Item .env.example .env }
```

Set `RABBITMQ_DEFAULT_PASS` to a unique password in the ignored `.env` file. A generated hexadecimal password can be used directly in both `.env` and the AMQP URI. The development username defaults to `retailflow_dev` and its virtual host defaults to `retailflow`. The broker rejects a blank password or the default `guest` credentials at startup. If you are setting up the shared Compose project for the first time, also set `POSTGRES_PASSWORD` for Compose configuration validation. [RabbitMQ access control](https://www.rabbitmq.com/docs/access-control)

```powershell
docker compose -p retailflow-local --profile dev config --quiet
docker compose -p retailflow-local --profile dev up --detach --wait --wait-timeout 120 rabbitmq
```

The default host ports are `5672` for AMQP and `15672` for management. If either is occupied, set `RABBITMQ_AMQP_PORT` or `RABBITMQ_MANAGEMENT_PORT` to an available port in `.env` and use that port in the checks below. New credentials and virtual host settings are applied when RabbitMQ initializes an empty volume. Editing `.env` later leaves the stored account and virtual host in place.

## Verify startup

For Prometheus queue, consumer, and connection metrics, see the [optional RabbitMQ monitoring setup](rabbitmq-operations.md).

Expect `healthy` in Compose, a `True` result from the host AMQP port check, and permissions for `retailflow_dev` on the `retailflow` virtual host. Substitute your configured username if you changed it. [RabbitMQ health checks](https://www.rabbitmq.com/docs/monitoring)

```powershell
docker compose -p retailflow-local --profile dev ps rabbitmq
docker compose -p retailflow-local --profile dev logs --tail 50 rabbitmq
docker compose -p retailflow-local --profile dev exec -T rabbitmq rabbitmq-diagnostics -q listeners
docker compose -p retailflow-local --profile dev exec -T rabbitmq rabbitmqctl -q list_user_permissions retailflow_dev
Test-NetConnection -ComputerName 127.0.0.1 -Port 5672 -InformationLevel Quiet
```

Open the local management UI and sign in with the development account. Check that it can see the `retailflow` virtual host. [Local management UI](http://127.0.0.1:15672)

## Configure the .NET Worker

Provision the topology and a separate `retailflow_worker` account using the [broker access procedure](infrastructure-access.md#rabbitmq). The standard local sign-in setup does this automatically. Store the restricted URI under `Messaging:ConnectionUri` in the Worker's local .NET User Secrets, or supply it through `Messaging__ConnectionUri`. [Local secrets setup](local-configuration.md#development-with-powershell-and-user-secrets)

```text
amqp://retailflow_worker:<encoded-password>@127.0.0.1:5672/retailflow
```

Percent-encode the username, password, and virtual host individually when they contain reserved URI characters. A Worker explicitly attached to `broker-local` uses `rabbitmq:5672` in the URI. The management port serves the browser UI. [RabbitMQ AMQP URI specification](https://www.rabbitmq.com/docs/uri-spec)

## Event topology

| Object | Purpose | Bindings |
| --- | --- | --- |
| `retailflow.events` | Durable topic exchange for committed RetailFlow events | The routing key is the event type. |
| `retailflow.audit.events` | Durable quorum queue owned by the event audit consumer | Exact keys `order.reserved`, `order.confirmed`, `order.cancelled`, `order.expired`, and `inventory.adjusted`. |
| `retailflow.analytics.orders` | Durable quorum queue for the order analytics projection | Exact keys `order.reserved`, `order.confirmed`, `order.cancelled`, and `order.expired`. |
| `retailflow.events.dlx` | Durable direct exchange for dead letters | Routes the exact keys `retailflow.audit.events.dead-letter` and `retailflow.analytics.orders.dead-letter`. |
| `retailflow.audit.events.dead-letter` | Durable quorum queue for audit deliveries that require operator review | Binds to `retailflow.events.dlx` on `retailflow.audit.events.dead-letter`. |
| `retailflow.analytics.orders.dead-letter` | Durable quorum queue for analytics deliveries that require operator review | Binds to `retailflow.events.dlx` on `retailflow.analytics.orders.dead-letter`. |
| `retailflow.replay.audit` | Restricted durable direct exchange for approved audit replay | Routes audit event types to `retailflow.audit.events`. |
| `retailflow.replay.analytics` | Restricted durable direct exchange for approved analytics replay | Routes order event types to `retailflow.analytics.orders`. |

Use the event type for routing and the payload schema version for decoding. Other event types need an explicit binding. A dead-lettered audit delivery goes to the dead-letter queue without a route back to the audit queue. The Worker creates the dead-letter target before declaring the source queue. [Event contracts](events.md) · [RabbitMQ dead lettering](https://www.rabbitmq.com/docs/dlx)

## Verify the Worker topology

With the broker running and the Worker's configuration set, start the Worker. Look for `Verified RabbitMQ topology for retailflow.events and retailflow.audit.events`. The message follows successful passive checks of the existing event exchange and four queues. Provision and verify bindings separately using the topology operator. A failed check logs the failure type and any AMQP reply code, then retries after 15 seconds. PostgreSQL order processing and the expiry worker can keep running while broker verification retries.

```powershell
dotnet run --project src/RetailFlow.Worker/RetailFlow.Worker.csproj
```

In another PowerShell window, inspect the declared objects. Substitute your configured virtual host if it differs from `retailflow`. These commands inspect broker state without consuming deliveries.

```powershell
docker compose -p retailflow-local --profile dev exec -T rabbitmq rabbitmqctl list_exchanges -p retailflow name type durable
docker compose -p retailflow-local --profile dev exec -T rabbitmq rabbitmqctl list_queues -p retailflow name type durable arguments messages_ready
docker compose -p retailflow-local --profile dev exec -T rabbitmq rabbitmqctl list_bindings -p retailflow source_name destination_name routing_key
```

Repeated or concurrent declarations of the same definitions preserve queued messages. RabbitMQ rejects incompatible existing definitions with `406 PRECONDITION_FAILED`. Treat a change to exchange type, queue type, or hard-coded queue arguments as a topology migration. Inspect and drain old queues as appropriate before moving traffic. The topology operator needs configure and binding access. The runtime Worker has only its publishing, consumption and monitoring permissions. See [broker privilege boundaries](infrastructure-access.md#rabbitmq). [RabbitMQ access checks](https://www.rabbitmq.com/docs/access-control)

## Delivery guarantees and limits

- The Worker sends persistent messages with publisher confirms and `mandatory` routing. A mandatory return identifies an unroutable publish even when RabbitMQ also confirms it. The Worker sets `published_at` only after a confirmed, routed publish. [RabbitMQ confirms](https://www.rabbitmq.com/docs/confirms)
- Consumers should manually acknowledge only after committing their work and deduplicate by consumer identity and event ID. A connection loss, a lost confirmation, or a failure before acknowledgment can cause duplicate deliveries. Concurrent consumers and redelivery can change the order in which work is observed. [RabbitMQ reliability](https://www.rabbitmq.com/docs/reliability)
- The audit quorum queue uses `at-least-once` dead lettering with `reject-publish` overflow. With the required broker feature enabled, it retains dead-lettered deliveries until their target confirms them. Dead-letter retries can produce duplicates, and an unavailable target can leave a backlog on the source. Publish with persistent delivery mode so copies on the durable dead-letter queue keep that mode. A single-node local broker has no replica redundancy. [Quorum queue dead lettering](https://www.rabbitmq.com/docs/quorum-queues#dead-lettering)
- The Worker verifies existing resources passively at startup and on new publishing or consuming channels. An operator provisions declarations and bindings separately. The RabbitMQ message ID and correlation ID match the JSON envelope. The routing test sends probe messages and observes both the primary and dead-letter routes.

## Run the outbox publisher locally

After migrating the development database and starting the broker, configure the Worker's database and AMQP connection settings. Run the Worker and commit an order transition or stock adjustment through the API to create an event. [Local configuration](local-configuration.md)

```powershell
dotnet run --project src/RetailFlow.Worker
```

The Worker logs the event ID, type, correlation ID, and attempt on successful publication. Failures log a stable error code and whether the event was quarantined. The [database delivery policy](database.md#delivery-and-retention-policy) describes retries, lease recovery, and duplicates.

## Publisher confirmations and duplicate delivery

RetailFlow uses RabbitMQ.Client 7.3.0 with both publisher confirmations and confirmation tracking enabled. With both options active, awaiting `BasicPublishAsync` waits for the broker acknowledgement correlated to that message. The Worker publishes with `mandatory: true` so a returned message cannot be mistaken for a successful delivery. The per-publish deadline is five seconds, subject to the shorter remaining batch budget. [RabbitMQ .NET confirmation tutorial](https://www.rabbitmq.com/tutorials/tutorial-seven-dotnet)

| Broker or client outcome | Outbox handling |
| --- | --- |
| Positive confirmation with no mandatory return | Set `published_at` under the current, unexpired claim. |
| Mandatory return | Record `unroutable` and schedule a retry within the attempt limit. |
| Negative confirmation | Record `broker_nack` and schedule a retry. Another bound queue may already hold a copy. |
| Connection or channel setup failure | Record `broker_unavailable` and retry with a new connection. |
| Publish or confirmation deadline | Record `publish_timeout`. The broker may already hold the message. |
| Connection or channel lost while publishing | Record `publish_unconfirmed`. The broker outcome is unknown. |

For connection failures and unknown outcomes, the Worker ends the batch and releases untouched claims. It retries or quarantines the affected event according to the attempt limit. A Worker shutdown leaves outstanding claims recoverable when their leases expire.

If a confirm is lost, or if the Worker stops after a confirm and before recording it in PostgreSQL, the retry uses the same RabbitMQ `MessageId` and JSON `eventId`. A consumer inserts a receipt using the unique `(consumer_name, event_id)` key in the same transaction as its database changes. If that receipt already exists, the consumer skips the changes and acknowledges the duplicate. Otherwise it applies the changes, commits, and then acknowledges. [RabbitMQ reliability guide](https://www.rabbitmq.com/docs/reliability)

## Audit consumer

The Worker subscribes to `retailflow.audit.events` and registers a scoped audit handler with the stable consumer name `retailflow.audit`. Its durable result is the `processed_messages` receipt with result code `processed`. The handler validates the envelope identity, routing key, and versioned payload before recording a result. Malformed deliveries and conflicting event metadata are rejected to the audit dead-letter queue. [Messaging reliability and verification](messaging-reliability.md)

The subscription uses manual settlement and processes one handler at a time. RabbitMQ limits outstanding deliveries per subscription using `Messaging__ConsumerPrefetch`, which defaults to `10` and accepts values from `1` to `100`.

| Handler result | Broker action |
| --- | --- |
| `Acknowledge` after durable work commits | Acknowledge that delivery on its original channel. |
| `Retry` or transient exception | Wait 1, 2, or 4 seconds before the next attempt, then requeue with `basic.reject`. After four failed attempts, reject without requeue. |
| `Reject` or non-transient exception | Reject without requeue on the current attempt so the broker dead-letters the delivery. |

The Worker retries transient PostgreSQL errors, including serialization failures and lock or statement timeouts, along with network I/O failures and timeouts. Malformed JSON, unsupported event versions, conflicting event metadata, and non-transient database failures go straight to `retailflow.audit.events.dead-letter`. An interrupted Worker leaves its delivery unsettled for RabbitMQ to recover.

The quorum queue's `x-delivery-count` tracks failures across Worker restarts. A failed redelivery with a missing or unusable count goes to the dead-letter queue. The short backoff occupies the current subscriber while it waits to requeue the delivery. The broker's delivery limit remains an additional guard for repeated connection or process failures. [Quorum queue delivery limits](https://www.rabbitmq.com/docs/quorum-queues#poison-message-handling)

On connection loss or broker cancellation, the Worker recreates the connection and subscription after a two-second delay. Shutdown cancels in-flight handlers, stops the subscription, and closes the channel so RabbitMQ can requeue unsettled deliveries. If a delivery returns after commit, the existing receipt lets the Worker acknowledge it without repeating processing. [RabbitMQ acknowledgements](https://www.rabbitmq.com/docs/confirms) · [Quorum queue delivery limits](https://www.rabbitmq.com/docs/quorum-queues#poison-message-handling)

The order analytics consumer uses its own subscription and the same settlement and retry policy. When inspecting analytics dead letters, use `retailflow.analytics.orders.dead-letter` and query receipts under the `retailflow.analytics.orders` consumer name. Approved replays route to the selected consumer. [Order analytics projection](database.md#order-analytics-projection)

## Inspect and replay dead-lettered events

Follow the [administrative event recovery procedure](event-recovery.md) to inspect queue counts and receipts, approve a fingerprint for one event, and use the restricted maintenance command for dead letters or quarantined outbox rows.

## Run the messaging integration tests

Use the [messaging metrics runbook](messaging-observability.md) to watch the outbox backlog, publication and consumer failures, retries, and dead-letter depth.

The [broker outage recovery test](broker-outage-test.md) verifies that an HTTP order request commits while RabbitMQ is stopped and that the original event is published and consumed after restart.

The [Worker crash fault matrix](worker-crash-fault-matrix.md) covers interrupted publication and consumer commits, including broker redelivery and duplicate suppression.

The test starts a disposable RabbitMQ 4.4.2 Testcontainer by default. It verifies the real startup declaration, all five event routes, the return of an unknown routing key, compatible and incompatible redeclarations, and delivery of a rejected message to the dead-letter queue with its original message ID.

```powershell
dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj -c Release --filter 'FullyQualifiedName~RabbitMqTopologyTests|FullyQualifiedName~OutboxWorkerTests|FullyQualifiedName~RabbitMqAuditConsumerTests|FullyQualifiedName~ProcessedMessageTests|FullyQualifiedName~OrderAnalyticsProjectionTests|FullyQualifiedName~WorkerCrashRecoveryTests'
```

The Worker tests start disposable PostgreSQL and RabbitMQ instances by default. They cover disjoint claims, lease expiry, broker unavailability, and shutdown. A test forces a real broker NACK while another queue accepts the same message. The confirmation tests withhold broker replies and exercise both timeout and disconnection after the broker has stored the message. A two-Worker test interrupts the PostgreSQL success update and verifies that the replacement delivery has the same message ID and body.

The consumer tests verify manual acknowledgements, prefetch, recovery after transient failure, delayed retries through exhaustion, immediate dead lettering for non-transient failures, confirmed replay with the original IDs and body, and subscription recovery. The receipt tests cover concurrent duplicate deliveries, rollback of both a receipt and a database effect, and broker redelivery after interrupting the Worker after commit and before acknowledgement.

To use an existing test broker, supply `RETAILFLOW_TEST_RABBITMQ` with an AMQP URI for an empty, disposable virtual host named `retailflow_test_*`. Use a dedicated vhost and credentials for each concurrent test run.

## Stop or reset the broker

For a normal shutdown, stop the service and keep its data volume.

```powershell
docker compose -p retailflow-local --profile dev stop rabbitmq
```

A reset permanently deletes local broker data, including saved users, virtual hosts, queues, and messages. Stop the Worker and preserve any broker data you need before confirming. The commands remove only the RabbitMQ volume for `retailflow-local`.

```powershell
docker volume inspect retailflow-local_rabbitmq-data
if ($LASTEXITCODE -ne 0) { throw 'Could not inspect the local RabbitMQ volume.' }
if ((Read-Host 'Type RESET to delete the local RabbitMQ volume') -ceq 'RESET') {
    docker compose -p retailflow-local --profile dev stop rabbitmq
    if ($LASTEXITCODE -ne 0) { throw 'Could not stop RabbitMQ.' }
    docker compose -p retailflow-local --profile dev rm -f rabbitmq
    if ($LASTEXITCODE -ne 0) { throw 'Could not remove the RabbitMQ container.' }
    docker volume rm retailflow-local_rabbitmq-data
    if ($LASTEXITCODE -ne 0) { throw 'Could not remove the local RabbitMQ volume.' }
    docker compose -p retailflow-local --profile dev up --detach --wait --wait-timeout 120 rabbitmq
}
```
