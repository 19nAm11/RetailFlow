# RetailFlow operations runbook

Run the commands from the repository root in PowerShell 7.3 or newer. The examples target the Windows development stack created by `scripts/local-auth.ps1`. Verify the project, database, and broker vhost before running a command. For a shared deployment, use its approved deployment controls, private endpoints, and operator credentials. The project name for the local sign-in stack is `retailflow-auth-local`, distinct from the standalone backend project in other guides.

**Read-only** commands inspect status, metrics, logs, or database metadata. Keep the output private and omit credentials, tokens, payloads, and personal data from incident notes. **Service-changing** commands start, stop, or restart processes and may interrupt work. Setup also applies migrations and provisions local accounts. **Data-changing** work such as migrations, event replay, restores, or cleanup requires a reviewed change for a shared environment.

## Start and stop normally

**Service- and data-changing, local development only.** On first setup or a checkout upgrade, stop older host processes and follow the [local sign-in prerequisites](local-sign-in.md). Review the legacy PostgreSQL volume instructions before setup if upgrading from Bookworm. Setup starts PostgreSQL, Keycloak, RabbitMQ, and Mailpit, applies the schema migrations and runtime grants, and prepares local identities and topology.

```powershell
pwsh -NoProfile -File scripts/local-auth.ps1 Setup
```

Start each host in its own terminal once dependencies and schema are ready. Open [RetailFlow](https://localhost:5173/) and verify access with the configured development account. Follow the separate guide if you need traces, metrics, or exported logs. [Local observability](local-observability.md)

```powershell
pwsh -NoProfile -File scripts/local-auth.ps1 Api
pwsh -NoProfile -File scripts/local-auth.ps1 Worker
pwsh -NoProfile -File scripts/local-auth.ps1 Web
```

Before handing off the environment, verify the local manager can sign in, reach the protected workspace, see the assigned store, and sign out. The smoke script uses the real development realm and browser. Run it after all three hosts are up. [Local sign-in verification](local-sign-in.md#verify-the-running-stack)

```powershell
Push-Location frontend
try { node --use-system-ca scripts/smoke-local-auth.cjs } finally { Pop-Location }
```

**Service-changing shutdown.** Stop the Web and API hosts with Ctrl+C to stop local traffic, then stop the Worker with Ctrl+C and allow it to exit before stopping dependencies. In deployment, withdraw API traffic and drain in-flight work using the platform. The local Stop action preserves containers, volumes, and accounts.

```powershell
pwsh -NoProfile -File scripts/local-auth.ps1 Stop
```

If you enabled the local dashboard and collector, stop their separate project with `pwsh -NoProfile -File scripts/local-observability.ps1 Stop`.

## Health checks and log inspection

**Read-only.** Check liveness and readiness separately. Expect HTTP `200` from both on the local healthy API. Liveness can stay `200` during a PostgreSQL outage. Readiness returns `503` if required checks fail or the host is starting or draining. Readiness is restricted to permitted peers in deployed environments. A refused connection or timeout calls for a listener and process check before interpreting dependency health. [Health probe reference](local-health.md)

```powershell
curl.exe -i --max-time 10 http://127.0.0.1:5080/health/live
curl.exe -i --max-time 10 http://127.0.0.1:5080/health/ready

$authDirectory = Join-Path $env:LOCALAPPDATA 'RetailFlow/local-auth'
$env:RETAILFLOW_LOCAL_AUTH_DIR = $authDirectory.Replace('\', '/')
$authCompose = @('compose', '-p', 'retailflow-auth-local', '--env-file', (Join-Path $authDirectory '.env'), '-f', 'compose.yaml', '-f', 'compose.local-auth.yaml', '--profile', 'dev')
docker @authCompose config --quiet
docker @authCompose ps --all
docker @authCompose logs --since 15m --tail 100 postgres rabbitmq
```

Reuse `$authCompose` for the following local commands. Check API and Worker JSON logs in their host terminals or the configured sink. Filter on UTC time, `Event`, `Operation`, `EventId`, and `CorrelationId`. `Published` indicates broker confirmation and outbox settlement. `AcknowledgementSent` indicates the consumer sent an acknowledgement. Confirm durable effects through database receipts. [Log field reference](operational-logging.md#reading-api-and-worker-logs) · [Trace an order](distributed-tracing.md#follow-one-order)

For an API error, capture the HTTP status, stable Problem Details `code`, `X-Correlation-ID`, and UTC time. A `401` on a protected endpoint without a session is expected. With a valid session, investigate a `403` through the role and store membership checks. Treat an expected stock `409` as a business rejection. For `5xx`, follow the correlation ID into server logs and check dependency readiness. If the response comes from a gateway and has no API correlation ID, start with the gateway logs. Avoid capturing bearer tokens, cookies, request bodies, or URLs with sensitive query values. [HTTP error contract](api-contract.md)

```powershell
curl.exe -i --max-time 10 http://127.0.0.1:5080/api/v1/users/me
```

## Restart one dependency

**Service-changing.** Capture status, logs, and backlog first. A restart interrupts connections and can cause redelivery. In a shared deployment, use its change procedure and confirm failover or outage impact. With the same Compose files and settings used to create the local service, choose one restart, then wait for health and inspect status. For a service that is merely stopped, use the `up` command alone.

```powershell
docker @authCompose restart rabbitmq
docker @authCompose up --detach --wait --wait-timeout 120 rabbitmq

# PostgreSQL alternative, during a local maintenance window
docker @authCompose restart postgres
docker @authCompose up --detach --wait --wait-timeout 120 postgres
```

Recheck API readiness, Worker connectivity, and queue progress. Avoid repeated restarts while the root cause is unresolved.

## Database connection problems

**Read-only.** If readiness fails, compare the listener check with the observer connection. `pg_isready` tests server acceptance from inside the container. It cannot prove the host network path, the API or Worker login, runtime grants, or the required schema. The `psql` example uses the configured observer service from the PostgreSQL operations guide.

```powershell
docker @authCompose exec -T postgres pg_isready -h 127.0.0.1 -p 5432
Test-NetConnection -ComputerName 127.0.0.1 -Port 15432 -InformationLevel Quiet
psql -X -d 'service=retailflow-monitor' -f scripts/postgres-operational-snapshot.sql
```

If the listener accepts connections, verify the configured hostname, database, TLS, and runtime login through the approved secret source. Check connection saturation, long transactions, locks, missing migrations, and recent grant changes. A healthy observer query does not establish that the API's runtime role has the required privileges. Verify readiness and a database-backed request after recovery. [PostgreSQL diagnostics](postgresql-operations.md)

## RabbitMQ outage

**Read-only.** Check the AMQP listener, alarms, queue depths, and consumer registration. Substitute the configured vhost if it differs from `retailflow`.

```powershell
docker @authCompose exec -T rabbitmq rabbitmq-diagnostics -q listeners
docker @authCompose exec -T rabbitmq rabbitmq-diagnostics -q alarms
docker @authCompose exec -T rabbitmq rabbitmqctl -q list_queues -p retailflow name messages_ready messages_unacknowledged consumers
```

The API can remain ready while RabbitMQ is unavailable. Committed orders and their outbox entries remain in PostgreSQL. Worker dispatch can retry eligible events, and affected consumers reconnect when the broker recovers. A Worker outage can also delay reservation expiration. Restore connectivity, address broker alarms or topology errors, then verify publication resumes, consumers return, and the oldest outbox age falls. Quarantined events require a separate review. [Broker outage exercise](broker-outage-test.md) · [RabbitMQ operations](rabbitmq-operations.md)

To enable native broker metrics for this sign-in stack, use its existing `$authCompose` arguments. This is a **service-changing** action and can recreate the local broker. The default scrape port binds to loopback only.

```powershell
docker @authCompose -f compose.rabbitmq-metrics.yaml up --detach --wait --wait-timeout 120 rabbitmq
curl.exe --fail --silent --show-error http://127.0.0.1:15692/metrics
```

## Stuck outbox events and consumer failures

**Read-only.** First compare outbox age and dispatch progress with RabbitMQ ready and unacknowledged depths. Sample the oldest unpublished rows from a `psql` session connected with an approved diagnostics role granted access to the selected outbox metadata. The standard PostgreSQL statistics observer needs a separate grant for this query.

```sql
BEGIN READ ONLY;
SET LOCAL statement_timeout = '5s';
SET LOCAL lock_timeout = '500ms';
SELECT event_id, event_type, occurred_at, claimed_at, dispatch_after_at,
       attempt_count, last_error_code, quarantined_at
FROM retailflow.outbox_events
WHERE published_at IS NULL
ORDER BY occurred_at, event_id
LIMIT 20;
COMMIT;
```

- **Pending outbox:** A future `dispatch_after_at` can indicate retry backoff. A claim can belong to a live dispatcher. Compare repeated readings, Worker logs, claim age, and publish failures before intervening. A non-null `quarantined_at` requires review before it can re-enter normal dispatch.
- **Ready work without consumers:** Check Worker startup, topology and permissions, then look for `ConsumerConnectionFailed`, `SessionEnded`, and `ConsumerStarted` in the affected queue's logs.
- **Unacknowledged work without progress:** Check handler duration, database waits, and settlement failures. Compare redeliveries, dead-letter growth, and consumer receipts. A broker acknowledgement by itself cannot establish that a particular business projection matches the source data.
- **Recovery is data-changing:** Preserve the event and its previous failure state. Fix the underlying issue and follow the single-event `recover-event` inspect, approve, and apply procedure. Reconcile a publish or acknowledgement with an uncertain outcome before retrying. Keep the original event ID and existing receipts so the consumer's deduplication remains effective. [Event recovery commands and approval](event-recovery.md)

## Failed migrations

Pause rollout and retain the failed command's version, exit code, and sanitized error. Keep schema-changing retries out of the API and Worker processes. **Read-only** checks compare the migration IDs present in the release with the IDs applied to the target. Build the release first. For the offline list, provide the design-time factory with valid connection-string syntax via a scoped environment setting. `--no-connect` prevents the offline list from opening a database connection.

```powershell
dotnet ef migrations list --no-connect --no-build --configuration Release --context RetailFlowDbContext --project src/RetailFlow.Infrastructure --startup-project src/RetailFlow.Api -- --environment Development
psql -X -d 'service=retailflow-monitor' -v migration_history=1 -f scripts/postgres-operational-snapshot.sql
```

The observer needs explicit access to migration history. Compare the history with the exact release and inspect the observed schema, lock waits, and migrator grants before choosing a fix. A missing history row cannot establish what happened to every statement. Applying a migration, executing rollback SQL, or restoring a backup is **data-changing**. Use the separate migrator identity and the reviewed [migration procedure](ef-core.md). Verify migration history, runtime grants, API readiness, and the affected business operation before resuming rollout.

For a staging application release failure, check the previous API and Worker images against the current schema and queued events. Use the [application rollback runbook](application-rollback.md) for the image-only procedure and verification.

## Close an incident

1. Record the affected environment, UTC start and end, release, symptoms, user impact, and relevant correlation or event IDs. Keep sensitive evidence in the restricted incident record.
2. Confirm liveness and readiness, a representative authorized API read, expiry Worker progress if impacted, and healthy queue processing. Check backlog ages, quarantine and dead-letter counts, and individual receipts or projections where relevant. Use an approved test record for any write smoke check.
3. Record interventions, approvals, and before-and-after evidence. Assign follow-up for remaining quarantined or dead-lettered events and any discrepancies. Observe the system under normal traffic before closing. [Operational alert thresholds](operational-alerts.md)

**Destructive operations:** Volume deletion, queue purging, truncation, manual deletion of outbox rows or receipts, and restoring over a live database require explicit authorization, a confirmed target, and an approved recovery plan. Use the separate [database backup and restore guidance](local-postgresql.md#back-up) and [local broker reset procedure](local-rabbitmq.md#stop-or-reset-the-broker) only when those operations are intended.

## Verification

Verified Compose configuration, status and log commands, dependency startup, diagnostics, restart, and shutdown using an isolated project with the pinned PostgreSQL 19.0 and RabbitMQ 4.4.2 images. The outbox SQL and migration history query ran against an empty database initialized by the real migration chain. The offline migration list also ran successfully. The local sign-in setup and shutdown wrappers are documented in the existing guide and were outside this rehearsal.

The following command passed 53 integration tests, including API health checks and order commit during broker outage. The tests use disposable infrastructure. [Local sign-in guide](local-sign-in.md)

```powershell
dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj -c Release --no-restore --filter 'FullyQualifiedName~HealthAndOpenApiTests|FullyQualifiedName~LivenessTests|FullyQualifiedName~OrderCommitsWhileRabbitMqIsStopped'
```
