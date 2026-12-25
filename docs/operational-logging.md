# Operational logging and audit privacy

For the optional loopback Collector and Aspire dashboard, see the [local observability walkthrough](local-observability.md).

## Scope and findings

The review covered the ASP.NET Core API, Worker, exception and validation responses, application metrics, PostgreSQL audit writers, frontend logging, browser test artifacts and the static Nginx example. It found exposure paths. The review did not establish that a live credential had been disclosed.

- Expiry polling and per-order retries previously supplied complete database exceptions to the logger. Provider messages, nested exceptions and database details could reach console output. The Worker now logs a fixed failure category, retry flag and relevant IDs.
- The old JSON console included ambient scopes. A safe message alone could still carry raw request paths or identities through scope fields. The [shared formatter](../src/RetailFlow.Infrastructure/Observability/OperationalLogging.cs) replaces default providers, ignores untyped scopes, and never renders the message, exception, category, original format, or arbitrary object values. New application events need a [registered code](../src/RetailFlow.Infrastructure/Observability/LogCode.cs) and approved field names and types. Unknown strings are omitted or classified as unknown.
- Catalog and store writes previously logged SKU, store code and actor. Maintenance logs included operator, reviewer, ticket, database and broker metadata. These fields were removed from routine telemetry. Database audit history and approval checks remain intact.
- The static web server previously recorded paths including identifiers. Its access records now contain only GET, HEAD or OTHER, HTTP status and response bytes. Nginx error diagnostics are a separate, restricted channel. Browser traces, video and screenshots are off in both Playwright configurations. Treat test failure snapshots, reports and command output as restricted even without trace archives.

## Reading API and Worker logs

Both hosts emit one JSON object per application log line. Parse stdout and stderr as separate streams. A fatal host error writes a classified `HostFailed` record on stderr and exits with code 1. Preserve the restricted command output boundaries below for manual recovery and rebuild jobs.

| Field | Meaning |
| --- | --- |
| `Timestamp`, `LogLevel` | UTC time and .NET severity. |
| `ServiceName`, `Environment` | `RetailFlow.Api` or `RetailFlow.Worker` and a known host environment. Custom environment names map to `Other` to avoid exposing private configuration. |
| `Operation` | The current request, job or delivery, such as `HttpRequest`, `ExpireOrders`, `DispatchOutbox` or `ConsumeEvent`. Unscoped diagnostics use the event name. Cache diagnostics carry the bounded action separately in `CacheOperation`. |
| `Event`, `Code` | Stable [application event](../src/RetailFlow.Infrastructure/Observability/LogCode.cs) and integer code, or a broad framework source and its numeric ID. |
| `TraceId` | 32 hex digits from the active W3C activity or a generated trace ID. A typed scope keeps the value stable across asynchronous work. Incoming trace context can influence this field. Never use it for authentication. |
| `CorrelationId` | Server-issued request UUID or a correlation UUID associated with the current event or worker operation. Unscoped startup and framework records get individual fallback IDs. |

Start with the response's `X-Correlation-ID`. Find the matching API request and business event, then filter Worker records by `CorrelationId`. Use `EventId` to distinguish individual outbox events, publication retries and consumer outcomes. With tracing enabled, the outbox retains the W3C trace parent and RabbitMQ carries it to both consumers. Trace IDs can change for legacy rows, missing parents and uninstrumented deployments. A malformed message may lack a usable ID, in which case a local correlation ID only identifies that delivery attempt. Independent polls and batches start fresh scopes.

Order creation and idempotent replay have separate event codes. Confirmation, cancellation, expiry and inventory adjustments include the relevant order or movement ID and store ID. Use the database for authoritative business counts. A request can fail after a write commits, and retry or replay logs can describe the same work multiple times.

## Retained operational fields

| Source | Approved information |
| --- | --- |
| API and Worker | UTC timestamp, severity, stable event name and numeric code. Framework warnings, errors and lifecycle events retain a broad source and numeric ID. Fatal command-line host failures emit a fixed HostFailed record and return a nonzero exit status. |
| Requests | Server-generated correlation UUID, bounded method, matched route template or unmatched, status, elapsed milliseconds and cancellation flag. A response's `X-Correlation-ID` links to the same attempt. |
| Business events | Relevant store, product, order, run, event and correlation UUIDs, activation flags, closure outcomes and consistency counts. IDs remain linkable and require restricted access. |
| Messaging | Known queue, exchange and event type, reason, retry delay, attempts, settlement and quarantine state, redelivery, queue counts, backlog age, prefetch and AMQP reply code. AcknowledgementSent means the client sent an acknowledgement. A committed receipt is the evidence for a consumer's transactional effect. |
| Failures | Database, broker, transport, timeout, cancellation, configuration or unexpected category. No stack, inner message, SQL, parameter values or provider reply text. Detailed EF errors and sensitive data logging are disabled. API and Worker startup reject `Include Error Detail=true`, `Log Parameters=true` and `Persist Security Info=true`. |

Operational records exclude request and response bodies, authorization and cookie headers, submitted correlation and idempotency keys, raw paths and queries, OIDC codes and claims, bearer tokens, passwords, private keys, connection strings, email, usernames, movement reasons and message payloads. Keep secrets out of these fields even in development. The exception handler returns a generic ProblemDetails response on unexpected failures. Validation responses may name approved input fields. Do not collect response bodies.

## Audit and report boundaries

| Record | Purpose and permitted access |
| --- | --- |
| `access_audit` | Append-only actor and target application UUIDs, optional store, action, outcome, time and controlled role changes. Allows security reviewers to reconstruct grants and revocations. External identities belong in the restricted account directory. |
| Orders, inventory movements and events | Domain history retains quantities, timestamps, actor or process, store, order and correlation IDs and required business details. Free-text reasons can contain personal information. Enter business reasons only and enforce existing store and role permissions. |
| Outbox and consumer receipts | Delivery and replay require the protected payload, status and retry metadata. Consumer receipts retain event and consumer IDs, type, version, time and result code. Preserve deduplication and replay guarantees under the [database retention policy](database.md#delivery-and-retention-policy). |
| Maintenance | The rebuild audit transaction retains the operator, ticket and report. Recovery approvals belong in the protected change system. The [rebuild](analytics-rebuild.md) and [recovery](event-recovery.md) commands intentionally return privileged reports on stdout, including database or broker identifiers, database login on rebuild and approval fingerprint on inspection. Keep stdout in the restricted job or ticket and diagnostics on stderr. Do not merge or forward these streams to a general log index. |

Restrict production telemetry to on-call operators and security responders. Limit audit reports to designated reviewers, maintenance operators and authorized business roles. Restrict export and log access to the collectors themselves. Audit reads and exports. Protect stored and transported records, backups and temporary downloads. Never paste raw diagnostic bundles into issues or chat.

**Proposed deployment retention** is 14 days for routine operational logs and 7 days for sampled sanitized spans if tracing is enabled. These are recommendations pending owner approval. The application emits records without managing collector expiry, RBAC or backups. Document the actual configured periods and verify deletion before release. Apply separate approved schedules and incident holds to business audit data. Never delete database history, outbox or receipt rows as a log cleanup step.

## Tracing and deployment checks

The API and Worker support opt-in [OpenTelemetry tracing](distributed-tracing.md) through a shared allowlisted source. The Worker [meter](messaging-observability.md) uses bounded labels. Framework activities, automatic agents, ingress, OIDC provider, PostgreSQL and broker diagnostics can emit data independently of the console formatter. Configure those sinks separately. Allow only route templates, status, timing, approved IDs and bounded results. Drop raw URLs, headers, query text, baggage, claims, SQL, parameters, messaging bodies, exception messages and stacks before export. Sample only after applying the field policy. Keep IDs out of metric labels.

Run the following from the repository root with the .NET SDK, PowerShell 7.3+ and Docker. Clear external test service overrides and use only disposable fixtures.

```powershell
dotnet build RetailFlow.slnx -c Release
pwsh -NoProfile -File tests/ci/operational-logging.tests.ps1
dotnet test tests/RetailFlow.IntegrationTests -c Release --no-build --filter "FullyQualifiedName~OperationalLogs|FullyQualifiedName~JwtAuthenticationTests|FullyQualifiedName~ConfigurationStartupTests|FullyQualifiedName~OrderExpiryTests|FullyQualifiedName~UserProvisioningTests|FullyQualifiedName~OrderCommitsWhileRabbitMqIsStopped"
```

The backend CI job runs the process check after the Release build. It parses the JSON envelope, checks both service identities, verifies nonempty IDs and operation names, and checks fatal error classifications. The process check starts loopback-only hosts with synthetic secrets and unreachable dependencies. It checks stdout and stderr, including startup failures, broker and database errors. [Formatter tests](../tests/RetailFlow.IntegrationTests/OperationalLoggingTests.cs) cover unmatched paths, query strings, bodies, cookies, keys, nested exceptions, spoofed scopes and unexpected fields. The [broker outage test](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.BrokerOutage.cs) compares server correlation and event IDs across the request, dispatch, consumer acknowledgements and database receipts.

For each deployed environment, send distinct fictional markers through invalid sign-in, callback query strings, bad JSON, an unknown path and a controlled dependency failure in staging. Search access and error logs, spans, collector queues, exported records, alerts and job artifacts privately. Require zero marker hits. Use a valid fictional order to verify correlation across all stages. Record only counts and redacted evidence. Verify access denial for an unapproved reader, collector expiry and audit retention separately. If a real secret is found, restrict the sink and follow [incident response](secret-management.md#accidental-exposure).

## Local verification, 2026-12-23

The final targeted Release run passed 214 integration tests with zero skipped. An earlier run passed 211 and failed three, including two AMQP startup failures and a missing outbox claim. The disposable test broker now verifies the forwarded AMQP connection before handing it to scenarios. The original assertions stayed in place. Both runs are in the ignored local `TestResults/logging` directory. The passing rerun does not establish why the claim was missing in the earlier run.

All four process checks passed. The static Nginx container logged 200 and 404 responses without the callback query or unknown-path markers. The browser suite passed 86 tests after a filter assertion was synchronized with the actual request. These checks cover the local system. Production export, permissions and expiration still need the deployment checks above.

References include the [OWASP logging guidance](https://cheatsheetseries.owasp.org/cheatsheets/Logging_Cheat_Sheet.html#data-to-exclude), [.NET console formatter documentation](https://learn.microsoft.com/en-us/dotnet/core/extensions/logging/console-log-formatter) and [Npgsql connection settings](https://www.npgsql.org/doc/connection-string-parameters.html).
