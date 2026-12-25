# Local observability

Use this profile on a trusted single-user development machine with fictional store data. Docker builds the Collector from a digest-pinned upstream binary and Alpine base so the image audit can inventory both. The standalone Aspire dashboard is also digest-pinned. RetailFlow runs on the host. The Collector accepts OTLP/HTTP protobuf on loopback, limits memory and batches all three signals, then forwards them over a dedicated bridge to the dashboard. The dashboard keeps recent telemetry in memory.

## Start and sign in

Install Docker Desktop with Linux containers, Docker Compose v2 and PowerShell 7.3 or newer. Run from the repository root.

```powershell
pwsh -NoProfile -File scripts/local-observability.ps1 Start
pwsh -NoProfile -File scripts/local-observability.ps1 Status
pwsh -NoProfile -File scripts/local-observability.ps1 Login
```

Wait for both services to be running. Open the generated browser login URL privately. The UI listens on [localhost:18888](http://localhost:18888). If the first login lookup is too early, repeat the Login command. The URL contains the dashboard's browser token. Keep the link and dashboard startup output out of screenshots, shared terminals and CI artifacts. RetailFlow and the dashboard have separate sign-ins.

The helper targets `collector` and `dashboard` under the `observability` Compose profile in a separate `retailflow-observability` project. It supplies a temporary interpolation value for the base model. PostgreSQL and the other development services stay in their own projects. With an existing ignored .env configured, the equivalent startup command is `docker compose -p retailflow-observability --profile observability up -d collector dashboard`. Keep the explicit targets because the base file also defines an unprofiled PostgreSQL service.

## Connect the application

Follow the ordinary [local setup and sign-in guide](local-sign-in.md) once. Launch the two hosts in separate terminals with the optional switch. Start the web app in its usual terminal.

```powershell
pwsh -NoProfile -File scripts/local-auth.ps1 Api -Observability
pwsh -NoProfile -File scripts/local-auth.ps1 Worker -Observability
pwsh -NoProfile -File scripts/local-auth.ps1 Web
```

Each opted-in host exports these signals. For a manual launch, set the same environment variables in that host's shell before starting it. The base URL alone does not activate exporters.

| Environment variable | Value |
| --- | --- |
| `OTEL_EXPORTER_OTLP_TRACES_ENDPOINT` | `http://127.0.0.1:4318/v1/traces` |
| `OTEL_EXPORTER_OTLP_LOGS_ENDPOINT` | `http://127.0.0.1:4318/v1/logs` |
| `OTEL_EXPORTER_OTLP_METRICS_ENDPOINT` | `http://127.0.0.1:4318/v1/metrics` |
| `OTEL_METRIC_EXPORT_INTERVAL` | `5000` milliseconds for this local profile |

Leave all three endpoint settings unset for ordinary development. Setup, authentication, API readiness, outbox dispatch, console JSON logs, local meter listeners and the public demo work independently of the collector. The switch is only for the API and Worker. The web app receives no collector credentials.

## Inspect one request

1. Send `curl.exe -i http://127.0.0.1:5080/health/live`. In **Traces**, choose `RetailFlow.Api` and open the recent `GET /health/live` server span. Look for the HTTP method, route template, status code and duration. For a protected example open Orders while signed in.
2. In **Structured logs**, select `RetailFlow.Api` and search for the response's `X-Correlation-ID`. Expand the completed request, then follow its trace link. The `TraceId` attribute also works in trace lookup. An authorization challenge is visible as HTTP 401. Exported logs contain the same approved fields as the JSON console. The dashboard's Console logs tab requires a different data source.
3. If a span is missing, check the time filter, incoming sampling decision and both hosts' settings. Allow several seconds for batches. A log can have a trace ID even when its trace was not sampled.

## Follow an order through both services

Use a signed-in development account with order write access. Choose a development store, create a product and receive stock if needed, then create an order and confirm it. The read-only demo sends no business requests.

1. Copy only the `X-Correlation-ID` response header for `POST /api/v1/orders` from browser developer tools. Filter structured logs on `CorrelationId`. Look for `OrderCreated` or `OrderReplayed`. Replays return the previous order. Search by the original order ID for its initial reservation.
2. Open the creation trace. Inspect the PostgreSQL client spans and the later `rabbitmq.publish` span. Expand the `rabbitmq.process` spans belonging to the audit and analytics queues. The [trace guide](distributed-tracing.md) describes how the parent survives an outbox retry. The trace can gain more spans after the HTTP response.
3. In **Structured logs**, select `RetailFlow.Worker`. Match `EventId` and `CorrelationId` through publication and consumer acknowledgements. One correlation can cover several events. Confirmation starts another HTTP request. Use `OrderConfirmed` to find its trace.
4. Check the protected order detail and sales analytics for business state. The dashboard is a short-lived diagnostic view. Consumer receipts and the database are the durable evidence of completed work.

## Investigate Worker failures

Filter **Structured logs** by `RetailFlow.Worker` and Warning or Error. Inspect `Event`, `Operation`, `FailureType`, `Queue`, `Reason` and attempt fields when present. Use [registered events](../src/RetailFlow.Infrastructure/Observability/LogCode.cs) for exact names.

| Observation | Where to look next |
| --- | --- |
| Topology or consumer connection errors | Verify broker reachability, vhost grants and declared queues. Compare sample availability and session failures. |
| Publication retries or delivery failures | Follow the event ID across attempts. Compare oldest pending age and dispatch failures. A successful commit can precede a delayed publish. |
| Handler failures, requeues or rejection | Compare the reason, queue, processing span and dead-letter depth. Follow the [messaging runbook](messaging-observability.md) before any recovery action. |
| Expiry scan or per-order failures | Inspect the expiry job duration and PostgreSQL status. If a process never starts, check its sanitized terminal output. Fatal startup errors outside the running logger stay on stderr. |

## Inspect metrics

Open **Metrics** and select a service. Generate a few requests and wait for at least two export intervals. Empty counters may appear only after their first increment.

- **API:** select `retailflow.http.requests` by route and status, then `retailflow.http.request.duration` for latency. Compare `retailflow.order.reservations` and `retailflow.order.confirmations` by outcome. Use the [stock rejection formula](metrics.md#stock-conflict-rate) to exclude replays, conflicts with idempotency keys and technical failures.
- **Worker:** compare `retailflow.outbox.pending`, `retailflow.outbox.published`, `retailflow.consumer.failures` and `retailflow.job.duration`. Separate handler failures from transport failures by reason. Verify [sample availability](messaging-observability.md) before interpreting a missing gauge as zero. Queue and database samples refresh every 15 seconds.

## Stop, troubleshoot and verify

Restart the API and Worker without `-Observability` to stop exporting. If using manual settings, clear the three endpoints in the launch shells first. Stop the dedicated profile with:

```powershell
pwsh -NoProfile -File scripts/local-observability.ps1 Stop
```

This removes the two containers and their network. Dashboard history and queued batches are ephemeral. There is no volume for telemetry. The Collector has a bounded memory queue and limited retries. An unavailable receiver can lose telemetry. Existing RetailFlow stores, orders and application infrastructure are independent of the profile.

For startup failures check Docker Desktop, port conflicts on 4318 or 18888, and the Collector's read-only [configuration](../deploy/observability/collector.yaml). The dashboard's internal OTLP/HTTP listener uses port 18890. The Collector sends uncompressed protobuf on that hop. Only loopback ports 4318 and 18888 are published. The intake trusts local processes. Keep both ports private, avoid untrusted workloads on the bridge and never forward production data to this profile. No Docker socket, host log directory or database credentials are mounted. Logs can contain linkable business IDs. Treat them as restricted even when using a development store.

After a Release build, stop the profile and use the optional end-to-end check with both ports free:

```powershell
dotnet build RetailFlow.slnx -c Release
pwsh -NoProfile -File tests/ci/observability-smoke.tests.ps1
```

The check creates a unique Compose project with a temporary dashboard API key, exercises a synthetic HTTP request and Worker dependency failures against unreachable loopback ports, and verifies the dashboard received the expected logs, spans and a metric-only resource. It removes the test project in a finally block. The ordinary CI network policy test renders both profile states without starting the stack.

References: [Collector configuration](https://opentelemetry.io/docs/collector/configuration/), [standalone dashboard](https://aspire.dev/dashboard/standalone/), [dashboard settings](https://aspire.dev/dashboard/configuration/) and [telemetry API](https://aspire.dev/dashboard/apis/).
