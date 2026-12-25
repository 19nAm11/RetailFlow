# RetailFlow API and Worker metrics

For the optional loopback Collector and Aspire dashboard, see the [local observability walkthrough](local-observability.md).

## Read and export

The API publishes the `RetailFlow.Api` meter. The Worker publishes `RetailFlow.Messaging`. Each is available to local .NET meter listeners independently of tracing and log levels. To inspect a running instance, use `dotnet-counters ps` and select its PID.

```powershell
dotnet-counters monitor --process-id <API_PID> --counters RetailFlow.Api
dotnet-counters monitor --process-id <WORKER_PID> --counters RetailFlow.Messaging
```

To enable periodic OpenTelemetry export, set the full OTLP/HTTP protobuf metrics endpoint in each host and restart it. For a development collector on loopback use the following setting.

```powershell
$env:OTEL_EXPORTER_OTLP_METRICS_ENDPOINT = "http://127.0.0.1:4318/v1/metrics"
```

Use HTTPS beyond loopback. Embedded credentials, query strings and fragments are rejected. Leave this setting empty to disable network export. Configure [tracing](distributed-tracing.md) independently. Only the selected application meter is exported by each host. Preserve per-instance identity in the collector before combining cumulative counters. The app supplies service and deployment environment. A collector should restrict access, distinguish replicas and alert on silent instances.

## Instruments

| Instrument | Type and unit | Dimensions and counting boundary |
| --- | --- | --- |
| `retailflow.http.requests` | Counter, requests | Once per request leaving the outer API middleware, including authorization failures, unmatched routes, errors and aborted requests. |
| `retailflow.http.request.duration` | Histogram, seconds | Same observations and tags. Time in the API pipeline, including downstream work and exception handling. |
| `retailflow.order.reservations` | Counter, attempts | One final `outcome` per authorized order creation sent to the creation service. A multi-item order contributes one result. |
| `retailflow.order.confirmations` | Counter, attempts | One final `outcome` per authorized confirmation submitted to the closure service. Cancellations and expirations are separate operations. |
| `retailflow.outbox.unpublished` | Observable gauge, events | All outstanding outbox rows, including quarantined rows. |
| `retailflow.outbox.pending` | Observable gauge, events | Unpublished minus quarantined in one PostgreSQL sample. Includes claims, backoff and events awaiting publication. |
| `retailflow.outbox.quarantined` | Observable gauge, events | Outstanding rows requiring investigation. |
| `retailflow.outbox.publish.failures` | Counter, failures | Dispatch problems by bounded `reason`. A failed attempt can eventually succeed. |
| `retailflow.consumer.failures` | Counter, failures | Delivery processing and transport failures by configured `queue` and fixed `reason`. Count failed delivery attempts separately from session and settlement faults. |
| `retailflow.job.duration` | Histogram, seconds | One elapsed interval per `job` invocation. `orders.expire` measures one expiry page, `outbox.dispatch` one dispatch batch, and `messaging.sample` one pair of concurrent probes. Includes empty, failed and interrupted runs, retries and time spent awaiting dependencies. Excludes the sleep between polls. |

HTTP labels are `method` (known verb or fallback), `route` (matched template or `unmatched`), and `status` (three-digit status, `aborted` or `other`). Durations use a monotonic clock. No HTTP labels contain client-provided paths, query parameters or headers. The order and job labels come from fixed code paths. Never add store, product, order, user, message or trace identifiers, exception messages, or idempotency keys to these series.

The OTLP exporter uses subsecond buckets starting at 5 ms for HTTP and 10 ms for jobs, with upper finite bounds of 30 and 120 seconds respectively. Aggregate bucket counts before calculating p95 or p99. Split by route or job to avoid mixing dissimilar workloads.

## Which outcomes need attention?

| Signal | Interpretation |
| --- | --- |
| Reservation `reserved` or confirmation `confirmed` | The operation returned a new committed transition. A subsequent response read or disconnected client can still produce an HTTP error. |
| Either `replayed` | A previous success was returned. Exclude this from new work. Internal transaction retries contribute only the final result. |
| Reservation `stock_rejected` | Normal inventory protection. At least one line could not be reserved, including a missing balance. Sustained increases can justify reviewing replenishment or synchronization. |
| Reservation `key_conflict`, `product_unavailable`, `store_unavailable`, `invalid_total` | Key reuse with a different cart, catalog or store eligibility, or an unsupported total. Review client behavior and catalog state. |
| Confirmation `expired` or `invalid_state` | The reservation reached its deadline or another transition won. Check expiry timing and competing actions. |
| Confirmation `insufficient_stock` or `reservation_conflict` | **Business integrity failure.** An existing reservation cannot be fulfilled. Reconcile stock, reservations and movement history before retrying. |
| Confirmation `store_unavailable` or `not_found` | Store or order no longer available when the transition ran. |
| Either `error` or `aborted` | A command raised an unexpected or infrastructure error, or the request was cancelled. For an uncertain commit use the original idempotency key or read the order before acting. |
| Consumer retries, terminal rejects, transport failures and growing pending age | Investigate delivery health independently from stock rejection. A failed attempt is not proof of permanent loss. Check the queue, receipt, quarantine and dead-letter signals in the [messaging runbook](messaging-observability.md). |

Requests that fail initial validation or access checks appear in HTTP telemetry only. These are operational measurements. A process can terminate between commit and measurement, or a retry can resolve a lost commit response as a replay. Use the database for authoritative sales and stock totals.

## Stock conflict rate

Calculate the percentage of decisive reservation attempts rejected for stock over a common window, such as five minutes. For each API replica calculate the increase of `retailflow.order.reservations` for each outcome, accounting for counter resets. Sum these increases across replicas first.

```text
R = reserved
S = stock_rejected
stock conflict percentage = 100 * S / (R + S)
```

For 90 new reservations, 10 stock rejections, 20 replays and 3 key conflicts the rate is **10%**. The denominator is 100. Show no data when there are no stock decisions. A never-observed rejection series can count as zero when successful decisions are present and collection is healthy. A missing host or failed scrape is unknown. A rate computed from counters works across time windows and replicas with unequal traffic. A process-local percentage averaged across instances would give low-volume stores or servers undue weight. An HTTP 409 alone cannot identify a stock conflict.

For a Prometheus backend that normalizes dots to underscores and appends `_total`, adapt the following query to the collector's actual metric names. Group or filter by environment before mixing deployments.

```promql
100 *
(sum(rate(retailflow_order_reservations_total{outcome="stock_rejected"}[5m])) or vector(0))
/
(sum(rate(retailflow_order_reservations_total{outcome=~"reserved|stock_rejected"}[5m])) > 0)
```

Use counter increases for throughput and event failures. For event processing failures filter `retailflow.consumer.failures` to `reason` values `transient`, `permanent_failure` and `retry_budget_unavailable`. The first means a retry is scheduled. The latter two indicate rejection. A delivery attempt counts once, even if settlement subsequently fails. Track session and settlement failures separately. Use max or latest for shared outbox depths across Worker replicas. If the PostgreSQL sample is unavailable, suppress stale backlog figures. A healthy empty sample reports zero.

See the [operational alert guide](operational-alerts.md) for severity, starting thresholds, and operator actions.

## Verification

Run the integration tests with disposable PostgreSQL and RabbitMQ and no external service overrides.

```powershell
dotnet test tests/RetailFlow.IntegrationTests -c Release --filter "FullyQualifiedName~HttpMetrics|FullyQualifiedName~OperationalMetrics|FullyQualifiedName~CreateOrder|FullyQualifiedName~OrderConfirmation|FullyQualifiedName~OrderTransactionRetry|FullyQualifiedName~OrderExpiryTests|FullyQualifiedName~OutboxWorkerTests|FullyQualifiedName~RabbitMqAuditConsumerTests"
```

The tests attach a real meter listener to the application, exercise replay, stock shortage, rollback and concurrent confirmation, sample backlog changes, and verify retry and batch observations. The loopback OTLP test checks that the HTTP counter and histogram reach the receiver while an unrelated meter and a synthetic private URL marker stay out of the export.
