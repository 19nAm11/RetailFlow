# Follow an order with OpenTelemetry

For the optional loopback Collector and Aspire dashboard, see the [local observability walkthrough](local-observability.md).

## Enable collection

1. Apply `PreserveOutboxTraceParent` using the [migration account and EF deployment procedure](ef-core.md). Apply it before upgrading either binary. It adds a nullable 55-character W3C parent to `retailflow.outbox_events` and prevents updates to that value. Older writers and existing rows can omit it. Keep the column during an application rollback until both new binaries are retired. Dropping it discards trace history.
2. Point both processes at a trusted OTLP/HTTP protobuf **traces** receiver. For a collector listening on the same development host set the following in each launch shell, then restart both services.

   ```powershell
   $env:OTEL_EXPORTER_OTLP_TRACES_ENDPOINT = "http://127.0.0.1:4318/v1/traces"
   ```

   Use HTTPS beyond loopback. Specify the full signal path. Embedded credentials, queries and fragments are rejected. Keep any collector authentication in the deployment secret store. Each container has its own loopback interface. Configure a reachable protected receiver if using containers.
3. The [shared SDK](../src/RetailFlow.Infrastructure/Observability/OperationalTracing.cs) creates a provider per process and exports only the `RetailFlow` activity source. The service names are `RetailFlow.Api` and `RetailFlow.Worker`. Leaving the setting empty disables this provider and exporter. The application does not provision a collector or trace store.

Use disposable data and restrict access to the trace backend. Start with a small verification workload. Parent sampling decisions, collector limits, interrupted processes and exporter failures can all leave gaps. During a prolonged broker outage, early spans can age out before the consumers run. Publication and settlement do not wait for the collector.

## Follow one order

1. In a development store, use the authenticated order form to reserve stock. In the browser network panel copy just the response **X-Correlation-ID** from `POST /api/v1/orders`. Find the API JSON record with that `CorrelationId` and event `OrderCreated`. A replay has its own request ID and emits `OrderReplayed`. Use the original creation record for the first reservation.
2. Copy the 32-digit `TraceId` from the log and use the trace ID lookup in the collector's trace backend. The HTTP server span uses the matched route template. PostgreSQL client spans show the command timings for authorization, stock reservation, the order and the outbox insert. The trace carries the parent of the transaction that staged the event. The original W3C parent is stored alongside the payload in the same commit.
3. Expand each `rabbitmq.publish` attempt. The publisher restores the persisted parent after the claim and injects its own span as the RabbitMQ `traceparent` header. Each retry is a sibling with a fresh span ID. A confirmed send can still be followed by a failed database settlement. Use the Worker publication log and persisted outbox state to check settlement.
4. Look under the successful publication for two `rabbitmq.process` spans. The audit and order analytics queues identify the two destinations. Each consumer has its own processing and database work. Requeue and redelivery can produce more attempts. Verify durable completion using the consumer receipts for the logged `EventId`. The consumer span covers the handler and broker settlement, including retry delay.
5. Confirmation and cancellation are separate requests. Use the authorized order history and the restricted [operational logs](operational-logging.md) to find their correlation IDs. An expiry originates in a Worker sweep. The poll that claims multiple events has its own batch trace. Legacy rows or missing and invalid parent headers fall back to local context. Use correlation and event IDs in logs in these cases.

## Data policy and verification

HTTP spans carry a bounded method, matched route template when available, and status. Unmatched paths use a fixed name. PostgreSQL spans mirror Npgsql client timing and error status under an active sampled operation. The driver source itself stays outside the export list. Messaging attributes use fixed operations, known exchanges and queues, and approved event types. Failed spans carry status without exception detail.

Only W3C version 00 trace and span IDs and the sampled bit cross the outbox and AMQP boundary. Message bodies, correlation properties, event versions and idempotency semantics are independent of tracing. No baggage or vendor state is forwarded. A caller or publisher can influence a parent ID. Never treat it as proof of identity, permission, or business success.

Keep raw URLs, request headers, SQL, parameters, database names, server addresses, message payloads, exception text and business or user IDs out of span names and attributes. Keep IDs out of metric labels. Avoid parallel automatic instrumentation that exports driver or framework activities independently of the shared source.

Run the Release build and these tests from the repository root with Docker available and external test service overrides cleared.

```powershell
dotnet build RetailFlow.slnx -c Release
dotnet test tests/RetailFlow.IntegrationTests -c Release --no-build --filter "FullyQualifiedName~OperationalTracing|FullyQualifiedName~BothConsumersRecover|FullyQualifiedName~MessagingPersistenceTests"
```

A loopback receiver checks an OTLP/HTTP export for synthetic private data. The outage test exports to memory, stops a disposable broker, submits an authorized order, and checks the persisted parent, producer, both consumer parents and PostgreSQL descendants after recovery. The privacy tests exercise malformed headers and synthetic private markers. Verify the configured collector's access controls, sampling, retention and filtering separately in each environment.
