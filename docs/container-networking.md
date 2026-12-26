# Local container networking and configuration

This guide applies to the [full backend Compose stack](local-backend-compose.md). The older host-run and local Keycloak projects have their own host port mappings.

| Client | Target inside Compose | Configuration | Host exposure |
| --- | --- | --- | --- |
| API, Worker, database bootstrap | `postgres:5432` | `Database__ConnectionString` for each runtime and `PGHOST` for bootstrap. Runtime logins are distinct. | None |
| Worker and topology bootstrap | `rabbitmq:5672` | `Messaging__ConnectionUri` with the `retailflow` vhost. Bootstrap and runtime users have separate permissions. | None, including broker management |
| API with `-Redis` | `redis:6379` | `Redis__ConnectionString` and `Redis__Enabled`. | None |
| API and Worker with `-Observability` | `https://collector:4318` | Three OTLP signal endpoints with their respective `/v1/` paths and the generated Collector certificate. | None |
| Collector | `dashboard:18890` | Internal OTLP export to Aspire. | Dashboard UI only at `127.0.0.1:18888` when enabled. |
| Operator or browser | API on container port `8080` | HTTPS on host `127.0.0.1:5543` by default. Override with `-ApiPort`. | Loopback only |

Docker resolves the service names on the shared bridge and selects the new address when a service is recreated. Keep connection settings on the service names and container ports. A container's `localhost` reaches that same container. It is appropriate for an in-container PostgreSQL listener probe and for the local API certificate name. Host-side callers use the loopback port. Keep the OIDC issuer URL reachable from the API container and consistent with the provider's discovery document and token `iss` claim. [Backend configuration](local-backend-compose.md)

The broker bridge is internal and shared by RabbitMQ, its topology job, and the Worker. The cache bridge is internal and shared by Redis and the API. The Collector intake bridge is internal and shared by API, Worker, and Collector. The API uses the PostgreSQL bridge as its default route. The launcher obtains that bridge's actual IPv4 subnet for the local readiness peer allowlist. A missing IPv4 subnet stops launch before the API starts. These bridges and their published-port rules are specific to this development project.

## Startup order and recovery

1. Compose starts PostgreSQL and RabbitMQ and checks their listeners. PostgreSQL accepting a connection is the prerequisite for the migration job. API readiness later checks runtime access and the required schema.
2. The launcher provisions the restricted AMQP login after RabbitMQ is healthy. The topology job declares resources with the separate bootstrap identity. With `-Seed`, the launcher waits for database initialization before running the guarded seed.
3. Compose checks for successful completion of the database and topology jobs before starting their dependent runtimes. The API depends on database initialization. The Worker depends on both jobs. The launcher then verifies HTTPS readiness and both Worker subscriptions.
4. After startup, Compose dependency conditions do not supervise runtime availability. PostgreSQL loss takes the API out of readiness while liveness stays up. A RabbitMQ outage does not affect API readiness. The existing Worker retries subsystems independently and reconnects consumers on broker recovery. Outbox claims and retained deliveries are recovered through the normal retry and settlement paths. Redis and telemetry remain optional. [Health probes](local-health.md#deploy-the-probes) · [Broker recovery](rabbitmq-operations.md)

## Troubleshoot a local project

Start with the launcher status and its HTTPS and Worker checks. Use the same project name and private settings file throughout. This example targets the default initialized project. The commands inspect status, health, and logs. Skip Redis and Collector log checks unless those services were started.

```powershell
pwsh -NoProfile -File scripts/local-backend.ps1 Status
pwsh -NoProfile -File scripts/local-backend.ps1 Verify

$project = 'retailflow-backend'
$localData = [Environment]::GetFolderPath('LocalApplicationData')
$state = Join-Path $localData "RetailFlow/$project"
$env:RETAILFLOW_BACKEND_STATE = $state.Replace('\', '/')
$dc = @('compose', '-p', $project, '--env-file', (Join-Path $state 'backend.env'),
    '-f', 'compose.yaml', '-f', 'compose.backend.yaml', '--profile', 'dev',
    '--profile', 'redis', '--profile', 'observability')

docker @dc config --quiet
docker @dc ps --all
docker @dc logs --tail 60 postgres database-init rabbitmq broker-init api worker
docker @dc exec -T postgres pg_isready -h 127.0.0.1 -p 5432
docker @dc exec -T rabbitmq rabbitmqctl -q list_queues -p retailflow name messages_ready messages_unacknowledged consumers
docker @dc port api 8080
docker network inspect --format '{{range .IPAM.Config}}{{println .Subnet}}{{end}}' "${project}_postgres-local"
docker volume ls --filter "label=com.docker.compose.project=$project"
```

| Symptom | What to inspect |
| --- | --- |
| DNS or connection refused | Check that both services are running and share the intended bridge. Verify the connection string uses the service name and container port. Check logs before restarting. Preserve the original database, broker, and vhost settings. |
| API liveness `200`, readiness `503` | Check PostgreSQL health, migration-job exit, runtime database grants, and connection saturation. A healthy `pg_isready` only proves PostgreSQL accepts connections. |
| Readiness `403` | Verify the published API port belongs to this project and the probe connects from the configured bridge. Use `Start` to recalculate the subnet after a network change. Do not widen access just to make a probe pass. |
| RabbitMQ healthy, no consumers | Check `broker-init`, vhost permissions, and the Worker logs for `ConsumerConnectionFailed`, `ConsumerReconnecting`, and `ConsumerStarted`. Verify live counts on both subscription queues. Investigate ready and unacknowledged depth separately. |
| API or dashboard cannot bind | Find the conflicting host listener. Choose a different local API port with `-ApiPort` or stop the other local dashboard. PostgreSQL, RabbitMQ, Redis, and OTLP need no host ports. |
| Credentials fail after restarting | Verify the private settings directory belongs to the same Compose project. Changing the bootstrap environment on existing PostgreSQL and RabbitMQ volumes does not reset their stored accounts. Recover or rotate credentials through the documented administrative flow. |

`Stop` preserves the project-scoped PostgreSQL and RabbitMQ volumes. Use the same project name and private settings on restart. Redis data, dashboard history, and the API's development pagination keys are ephemeral. Do not remove volumes to troubleshoot connectivity. Back up the intended database and follow the reviewed recovery procedure before any reset. [Incident runbook](runbook.md) · [PostgreSQL backups](postgresql-backups.md)

## Verification

The Compose configuration regression test checks service-name connections, private bridges, loopback publication, startup conditions, and volume mounts. It also checks the existing host-run layout. Run it with `pwsh -NoProfile -File tests/ci/infrastructure-network.tests.ps1`.

On Docker Desktop with Compose 5.8.1, one clean seeded project passed these checks:

- Docker timestamps showed database initialization completed before API startup, and both initialization jobs completed before Worker startup. Overriding the disposable migration job to exit `42` blocked both runtimes.
- While RabbitMQ was stopped, API readiness stayed `200` and the Worker logged reconnect attempts. Both durable queues regained consumers after broker startup without replacing the Worker container.
- While PostgreSQL was stopped, liveness stayed `200` and readiness returned `503`. Readiness returned to `200` without replacing the API once PostgreSQL recovered.
- Replacing both dependency containers preserved the original named volumes and both seeded orders. The existing API and Worker recovered against the replacement containers.

The outage and replacement exercises used fictional data in one local development project. They do not establish recovery timing or high availability for a hosted environment.
