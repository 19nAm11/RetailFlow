# RabbitMQ monitoring and incident diagnostics

Enable RabbitMQ's native Prometheus exporter locally with the optional Compose overlay. If you started RetailFlow with `scripts/local-auth.ps1`, use the [sign-in stack command](runbook.md#rabbitmq-outage) to update that broker. The startup command below is for the standalone `retailflow-local` project and its [broker credentials](local-rabbitmq.md#start-the-broker). Adding or removing the overlay can briefly recreate the broker container. The existing named volume is reused.

```powershell
docker compose -p retailflow-local -f compose.yaml -f compose.rabbitmq-metrics.yaml --profile dev up -d --wait rabbitmq
$brokerMetrics = 'http://127.0.0.1:15692'
$brokerVhost = [Uri]::EscapeDataString('retailflow')
curl.exe --fail --silent --show-error "$brokerMetrics/metrics"
curl.exe --fail --silent --show-error "$brokerMetrics/metrics/detailed?vhost=$brokerVhost&family=queue_coarse_metrics&family=queue_consumer_count&family=queue_delivery_metrics"
```

If you use a custom vhost or port, substitute its value. `RABBITMQ_METRICS_PORT` controls the published local port. The exporter is credential-free and published only on loopback. It exposes operational information such as queue and vhost names. For shared deployments, enable the plugin on broker nodes and restrict the listener to the monitoring network or use your platform's protected scrape endpoint. Keep it off public ingress. The application still sends its own telemetry via OTLP. [RabbitMQ Prometheus exporter](https://www.rabbitmq.com/docs/prometheus) · [RetailFlow metrics](metrics.md)

## What to scrape

Start with a 15-second scrape interval for `/metrics` and `/metrics/detailed`. Set the repeated `family` query parameters as shown above and restrict the detailed scrape to the RetailFlow vhost. Keep `vhost` and `queue` labels for queue diagnostics and retain node identity for broker totals. On a cluster, scrape each node and select the authoritative series for each queue before aggregating. Keep misses and failed scrapes visible as unknown. Sum increases of per-node counters as needed, accounting for resets. Avoid `/metrics/per-object` for routine monitoring. [RabbitMQ metric endpoints and families](https://www.rabbitmq.com/docs/prometheus#prometheus-endpoints-metrics)

| Signal | Metric and interpretation |
| --- | --- |
| Ready and total depth | `rabbitmq_detailed_queue_messages_ready` is work waiting for delivery. `rabbitmq_detailed_queue_messages` includes ready and unacknowledged messages. Split audit and analytics so one queue cannot hide the other. |
| Unacknowledged messages | `rabbitmq_detailed_queue_messages_unacked` is delivered work awaiting acknowledgement. Compare with consumer count, configured prefetch, and acknowledgement progress. RetailFlow's default prefetch is 10 per consumer, with one active handler per consumer session. |
| Consumer health | `rabbitmq_detailed_queue_consumers` counts registered consumers. Check that `rabbitmq_detailed_queue_messages_acked_total` advances when work is waiting. Use `rabbitmq_detailed_queue_messages_redelivered_total` to detect repeated delivery. A scrape can omit delivery counters before the corresponding activity has occurred. |
| Connection and authentication failures | `rabbitmq_auth_attempts_failed_total{protocol="amqp091"}` counts AMQP authentication attempts rejected by the broker. Increases in `rabbitmq_connections_opened_total` and `rabbitmq_connections_closed_total` show connection churn, including the Worker's short-lived monitoring probes. For failures that never reach RabbitMQ, use `retailflow.outbox.publish.failures{reason="broker_unavailable"}`, `retailflow.consumer.failures{reason="session_failure"}`, and `retailflow.messaging.sample.available{source="rabbitmq"}`. These application signals also cover channel, topology, and session faults. Check the classified logs to identify the failure stage. |
| Dead-letter backlog | Use ready and unacknowledged depth on `retailflow.audit.events.dead-letter` and `retailflow.analytics.orders.dead-letter`. A ready message warrants inspection. Cross-check `retailflow.consumer.dead_letter.ready{queue=...}` for ready depth as seen by the Worker. These are snapshots of outstanding messages. A flat depth can hide new arrivals while an operator is replaying messages. |

## Correlate with the outbox

Plot `retailflow.outbox.pending`, `retailflow.outbox.oldest_pending.age`, and increases in `retailflow.outbox.published` and `retailflow.outbox.publish.failures` beside the queue series. Check `retailflow.messaging.sample.available` for both `postgres` and `rabbitmq` before interpreting Worker gauges. Use the latest valid shared outbox reading across Worker replicas. A confirmed and settled publish can route to multiple queues. Each queue binds its own event set and at-least-once delivery can add redeliveries, so broker and outbox totals will differ. [Messaging metric definitions](messaging-observability.md) · [Trace an order through messaging](distributed-tracing.md#follow-one-order)

| Symptom | First checks and recovery |
| --- | --- |
| Outbox age and depth rise while settled publishes stall | Check Worker dispatch and classified publish failures. If the broker scrape responds but AMQP failures rise, verify the AMQP listener, network path, TLS, credentials, and vhost permissions. Check broker resource alarms and routing if connections are healthy. After recovery, verify settled publishes resume and oldest pending age falls. |
| Outbox drains while ready depth grows and consumer count is zero | Check that the Worker and expected handler are running, then examine consumer connection, topology, and permission errors. Verify the consumer registers and acknowledgements resume. A dead-letter queue normally has no continuous consumer. |
| Consumer count is positive, unacknowledged depth stays high, and acknowledgements stall | Compare unacknowledged depth against registered consumers and prefetch. Check handler traces for PostgreSQL connectivity, locks, or transaction latency. Rising redeliveries and `retailflow.consumer.failures` can indicate a retry loop or repeated session loss. Restore the dependency and confirm progress before tuning prefetch or adding consumers. |
| Dead letters grow or the outbox has quarantined rows | Check `permanent_failure` and `retry_budget_unavailable` reasons and look for schema or configuration errors. Use `EventId` and `CorrelationId` in restricted logs and traces to find a representative failure. Preserve affected messages and follow the supported recovery procedure after correcting the cause. |

Investigate a business queue with ready work and zero consumers for two minutes, or ready depth rising for five minutes without matching acknowledgement progress. Treat these as initial triage windows and use the [operational alert guide](operational-alerts.md) for escalation. Use read-only checks before intervening. For the default development vhost run the following commands from the monitored broker's Compose project. [RabbitMQ monitoring guidance](https://www.rabbitmq.com/docs/monitoring)

```powershell
docker compose -p retailflow-local --profile dev exec -T rabbitmq rabbitmqctl -q list_queues -p retailflow name messages_ready messages_unacknowledged consumers
docker compose -p retailflow-local --profile dev exec -T rabbitmq rabbitmq-diagnostics -q alarms
```

An alert alone does not authorize purging queues, requeuing a backlog, deleting outbox rows, or restarting the broker. Use the [replay and reconciliation procedure](local-rabbitmq.md#inspect-and-replay-dead-lettered-events) and check durable consumer receipts before declaring recovery. For a local smoke check, verify the detailed scrape reports both subscription queues and both dead-letter queues after topology is initialized, then compare nonzero counts with the read-only queue listing. Confirm a missing exporter produces a scrape failure and leaves existing Worker telemetry useful.
