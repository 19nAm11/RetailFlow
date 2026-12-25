# RetailFlow operational alerts

These thresholds are starting assumptions for a deployed environment. Tune them against measured traffic, normal retry behavior, and the impact of delayed orders before adopting service objectives. Evaluate rules every 30 seconds as a starting point.

- **Warning** opens an operations ticket or sends a team notification. Investigate during staffed hours unless impact calls for escalation.
- **Critical** pages the on-call operator for sustained user impact, a workflow that has stopped progressing, or a confirmed service outage.
- Evaluate per environment and deployment. Group Worker alerts by job or queue and latency alerts by route. When a confirmed dependency outage explains several alerts, page once and keep the related signals visible in the incident.
- Treat missing telemetry as a separate monitoring warning after three missed reporting intervals. Check the process, collector, and scrape path. Require fresh data before clearing an alert. Sum per-instance counter increases and histogram buckets across replicas. Use the latest valid sample for gauges backed by the same PostgreSQL database.

## Persistent outbox backlog

- **Warning** when `retailflow.outbox.pending` is positive and `retailflow.outbox.oldest_pending.age` exceeds 120 seconds for five consecutive minutes. Require a fresh PostgreSQL sample with `retailflow.messaging.sample.available{source="postgres"}` equal to `1`.
- **Critical** when the same condition persists above 600 seconds for five minutes. Pending includes delayed and claimed events. Inspect `retailflow.outbox.quarantined` separately so an empty pending queue cannot hide quarantined rows.
- **Operator action** Check whether `retailflow.outbox.published` is increasing, then inspect Worker logs, publish failure reasons, PostgreSQL availability, and RabbitMQ routing. Restore the affected dependency and confirm the oldest age declines and publication resumes. Preserve quarantined events and use the documented replay procedure after correcting the failure. [Messaging observability](messaging-observability.md) · [RabbitMQ recovery](local-rabbitmq.md)

## Repeated Worker failures

- **Warning** on at least five failures in a rolling five-minute window for a publisher, consumer queue, or expiry job. Use increases in `retailflow.outbox.publish.failures`, `retailflow.consumer.failures` grouped by queue, and `ExpiryScanFailed` or `OrderExpiryFailed` logs for expiration. Filter consumer processing failures to `transient`, `permanent_failure`, and `retry_budget_unavailable`. Track repeated session or settlement failures separately. Inspect an individual permanent rejection or dead letter even at low volume.
- **Critical** when the warning continues for ten minutes and the affected workflow stops making progress despite waiting work. Examples include no settled publishes with a pending outbox, no successful consumer processing with queue work waiting, or repeated expiry errors while due reservations remain open.
- **Operator action** Identify the job or queue and distinguish transient dependency failures from rejected events. Check for a crash loop and correlate a representative failure using trace or event IDs in logs. Confirm the next successful dispatch, delivery, or expiry after recovery. `retailflow.job.duration` measures elapsed work and cannot establish success on its own. [Worker metrics and failure reasons](metrics.md)

## High unexpected API error rate

- **Warning** when HTTP `5xx` responses reach 2% of completed business API responses, with at least 5 errors and 50 completed responses in a rolling ten-minute window.
- **Critical** when `5xx` responses reach 5%, with at least 10 errors and 50 completed responses in five minutes. For a low-traffic deployment, also page if at least five business requests complete with `5xx` and none complete with a non-`5xx` status in that window.
- **Operator action** Compute the ratio from `retailflow.http.requests` using numeric status values and business route templates. Exclude health probes and nonnumeric statuses such as `aborted`. Expected stock conflicts and other `4xx` responses do not enter the numerator. Break down by route and status, then check correlated exceptions, readiness, dependencies, and recent releases. Check gateway errors separately for failures before traffic reaches the API. Confirm error rates recover before closing. [API metric definitions](metrics.md)

## PostgreSQL connectivity failure

- **Warning** after three consecutive failed read-only PostgreSQL connectivity checks at 30-second intervals from the application network, or fresh Worker PostgreSQL samples reporting `0` throughout that window. Inspect either signal to determine whether the failure is connectivity, credentials, or the runtime database contract.
- **Critical** when every API replica expected to serve traffic fails `/health/ready` for one minute and a PostgreSQL probe or classified PostgreSQL connection error confirms database unavailability. A readiness failure alone can indicate startup, draining, schema, or grant problems. Run readiness probes from an allowed operations network. Classify proxy, permission, and probe configuration errors separately.
- **Operator action** Check PostgreSQL health, network connectivity, connection pool saturation, and runtime credentials or grants. Keep unready replicas out of rotation. Check `/health/live` separately for process health, and verify ready responses and successful database-backed requests after recovery. [Probe semantics and access](local-health.md)

## Order-processing latency degradation

- **Warning** when the rolling five-minute p95 of successful order creation or confirmation exceeds one second for ten consecutive minutes, with at least 30 observations per route in each window.
- **Critical** when the same rule exceeds two seconds. Calculate p95 from `retailflow.http.request.duration` for `POST /api/v1/orders` with status `201` and `POST /api/v1/orders/{id:guid}/confirm` with status `200`, evaluated separately. Creation replays return `200` and are excluded. Confirmation `200` includes requests for orders already confirmed. A window below the sample minimum is inconclusive.
- **Operator action** Check API error rates and timeouts alongside latency. Inspect slow request traces for database time, lock waits, and transaction retries. Investigate asynchronous delays separately using outbox age and message traces. HTTP duration covers the API pipeline. Consumer completion requires a separate confirmed end-to-end measurement. Verify latency recovers under representative traffic. [HTTP histogram and dimensions](metrics.md)

## Validate before enabling paging

Exercise the rules in an isolated environment. Use a disposable broker outage to observe backlog growth and recovery, induce a controlled Worker failure, and interrupt a disposable PostgreSQL connection to compare readiness with liveness. Use a controlled workload to check error and latency thresholds, including low traffic, stock conflicts, and missing telemetry. Confirm warnings, pages, and recovery notifications reach the correct owner. Record the observed detection and recovery times before tuning thresholds.
