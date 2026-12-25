# Messaging metrics and demo alerts

The Worker emits structured JSON logs with UTC timestamps and publishes the `RetailFlow.Messaging` .NET meter. A read-only monitor samples PostgreSQL and RabbitMQ immediately and every 15 seconds. The probes run independently with a five-second cancellation budget. If a probe fails, its data gauges stop reporting and the availability gauge drops to `0`. The Worker logs the outage and recovery as state changes. Enable debug logging for `RetailFlow.Worker.MessagingMonitor` to see every sample.

See [Follow one order](distributed-tracing.md#follow-one-order) for request, PostgreSQL, outbox and RabbitMQ spans and their relationship to the existing metrics.

See [API and Worker metrics](metrics.md) for OTLP export, request and order outcomes, the stock conflict rate, and background job timing.

See [RabbitMQ operations](rabbitmq-operations.md) to enable broker-native queue, consumer, and connection metrics and correlate them with the outbox.

## Watch a demo

Use the existing [Worker setup](local-rabbitmq.md) to start RetailFlow. In another terminal, use the `dotnet-counters` diagnostic tool to locate the Worker process and view its live meter. Select the Worker PID from the first command. [Microsoft dotnet-counters documentation](https://learn.microsoft.com/dotnet/core/diagnostics/dotnet-counters)

```powershell
dotnet-counters ps
dotnet-counters monitor --process-id <WORKER_PID> --refresh-interval 5 --counters RetailFlow.Messaging
```

For a dashboard, collect the `RetailFlow.Messaging` meter with your metrics collector and use the demo thresholds below. Use the latest value or max across Worker replicas for shared gauges, since each Worker observes the same database and queues. Sum counter increases across replicas, preserving queue and reason where useful. Counter totals reset with each Worker process. Treat missing samples or a missing Worker as unknown and alert separately on loss of telemetry.

| Metric | Meaning | Labels |
| --- | --- | --- |
| `retailflow.outbox.unpublished` | All rows without a publication timestamp, including claimed, delayed, and quarantined rows. | None |
| `retailflow.outbox.pending` | Unpublished events outside quarantine, including delayed and claimed rows. | None |
| `retailflow.job.duration` | Histogram of seconds per dispatch batch, expiry scan or messaging sample, excluding idle delay. | `job` |
| `retailflow.outbox.quarantined` | Unpublished rows requiring operator action. | None |
| `retailflow.outbox.oldest_unpublished.age` | Age in seconds of the oldest unpublished event, including quarantine. Zero when empty. | None |
| `retailflow.outbox.oldest_pending.age` | Age in seconds of the oldest unpublished event outside quarantine. Zero when empty. | None |
| `retailflow.outbox.backlog.active` | `1` when the oldest pending event is at least 120 seconds old. Logs a warning on activation and an information event when cleared. | None |
| `retailflow.outbox.published` | Counter of broker-confirmed publications whose outbox row was successfully settled. | None |
| `retailflow.outbox.publish.failures` | Counter of dispatch failures such as broker unavailability, timeout, NACK, unroutable messages, and claim or database failures. One event can encounter several failures. | `reason` |
| `retailflow.consumer.failures` | Counter of rejected deliveries, transient processing failures, exhausted retries, and session or settlement failures. | `queue`, `reason` |
| `retailflow.consumer.dead_letter.ready` | Ready messages currently in each dead-letter queue. RabbitMQ passive queue declarations report ready depth. [RabbitMQ .NET client guide](https://www.rabbitmq.com/client-libraries/dotnet-api-guide#passive-declaration) | `queue` |
| `retailflow.messaging.retry.attempts` | Outbox publishes started after the first claim attempt, and consumer requeue requests issued after backoff. | `stage` and `queue` for consumption |
| `retailflow.messaging.sample.available` | `1` when the last probe for the source succeeded, otherwise `0`. | `source` |

Metric labels use fixed stage, source, queue, and reason values. Event and correlation IDs appear in structured logs when available. Logs include the attempt, retry delay, and settlement outcome where applicable. They omit payloads, credentials, and raw exception messages.

Use `Event`, `Code`, `CorrelationId` and `EventId` in the [operational JSON schema](operational-logging.md). `Published` follows confirmed publication and successful settlement in PostgreSQL. `AcknowledgementSent` records the client acknowledgement per queue. Verify the corresponding consumer receipts for durable effects.

## Demo thresholds and responses

| Signal | Acceptable demo behavior | Investigate when | Operational response |
| --- | --- | --- | --- |
| Pending outbox | Age under 30 seconds in steady state. After a two-minute broker outage with up to 100 queued events, expect the backlog to drain within two minutes of recovery. | `backlog.active = 1`, or at least 100 pending rows for one minute. Pending depth is `unpublished - quarantined`. The age indicator can fire during an intentional outage. | Check if the Worker is running and PostgreSQL and RabbitMQ are reachable. Compare publish and failure counters. Once RabbitMQ recovers, watch pending age and depth fall and verify consumer receipts for the affected event IDs. |
| Publish failures and retries | Zero against a healthy broker. Brief spikes are expected during fault tests. | At least five publish failures per minute for two consecutive minutes, or any new quarantined row. | Group failures by reason. Check connectivity for `broker_unavailable` and `publish_timeout`. Check topology for `unroutable` and queue health for `broker_nack`. Review quarantine before attempting recovery. |
| Consumer failures and retries | Zero for valid traffic in a healthy demo. | At least five consumer failures per queue per minute for two consecutive minutes, or retry activity with a growing backlog. | Check Worker logs by queue, event and correlation ID. Fix transient PostgreSQL or connectivity failures. Inspect the message and schema for permanent rejection. |
| Dead letters | Zero ready messages on both queues. | Any nonzero ready count. A single message warrants inspection. | Preserve the message and diagnose the failure. Follow the broker replay procedure after correcting the cause. |
| Probe availability | `1` for both sources once PostgreSQL and RabbitMQ topology are available. | `0` for 30 seconds or a missing Worker series. | Check the Worker process, schema migrations, broker connectivity and passive-declare permissions. Confirm a fresh sample before interpreting depth or age. |

[RabbitMQ inspection and safe replay](local-rabbitmq.md) · [Broker outage recovery test](broker-outage-test.md) · [Worker crash tests](worker-crash-fault-matrix.md)

Cross-check the PostgreSQL gauges in a read-only session on the demo database.

```sql
SELECT count(*) AS unpublished,
       count(*) FILTER (WHERE quarantined_at IS NOT NULL) AS quarantined,
       min(occurred_at) AS oldest_unpublished_utc,
       min(occurred_at) FILTER (WHERE quarantined_at IS NULL) AS oldest_pending_utc
FROM retailflow.outbox_events
WHERE published_at IS NULL;
```

The database probe aggregates the live table using PostgreSQL time and a bounded timeout. For a deployment with a large retained outbox, measure the query plan and cost with realistic data before tightening the sampling interval.

## Verify the signals

The integration tests observe the Worker meter while running against real PostgreSQL and RabbitMQ. They verify backlog and dead-letter indicators on both sides of recovery, count failed publish attempts separately from retries, and verify the consumer retry counts when a message exhausts its retry budget.

```powershell
dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj -c Release --filter 'FullyQualifiedName~OutboxWorkerTests'
dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj -c Release --filter 'FullyQualifiedName~RabbitMqAuditConsumerTests'
```
