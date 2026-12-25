# Health probes and local OpenAPI

| Endpoint | Success | Dependency failure | Access |
| --- | --- | --- | --- |
| `/health/live` | `200` with `{"status":"ok"}` when the API responds | Liveness stays healthy during a dependency outage | Public |
| `/health/ready` | `200` with `{"status":"ok"}` when the API accepts database-backed traffic | `503` Problem Details with code `service-unavailable` | Local loopback in Development, allowlisted operations networks in deployed environments |
| `/openapi/v1.json` | Generated OpenAPI document for the current API | The document is generated from endpoint metadata | Local loopback in Development. The route is absent in other environments. |

The versioned paths `/api/v1/health/live` and `/api/v1/health/ready` have the same behavior. Both aliases return `Cache-Control: no-store`. Send plain GET requests without credentials. Only the mapped probes skip bearer discovery. The peer network restriction still applies to readiness.

## What each probe verifies

**Liveness** exercises the running API request pipeline and returns a small JSON response. No database connection, cache lookup, token discovery, broker call, telemetry export or Worker heartbeat is required. A crash, hang or unreachable listener appears as a refused connection or timeout. A responding API stays live while it drains.

**Readiness** first verifies the actual connection peer. Development accepts loopback only. Other environments require the operations CIDR allowlist. The API must have completed startup and must still be accepting traffic when the required checks finish. A missing required registration, failed or degraded check, or shutdown signal yields `503`. Invalid startup configuration can prevent the listener from opening at all.

[PostgreSQL readiness](../src/RetailFlow.Infrastructure/Health/PostgresHealthCheck.cs) uses the configured runtime login and the application's connection pool settings. A single catalog-only SELECT checks that PostgreSQL is out of recovery, the session permits writes, and representative permissions exist for reading users, creating orders, updating inventory and inserting the outbox trace parent. A fresh empty database, missing required outbox column, read-only connection, wrong grants or unavailable connection fails readiness. These checks do not scan business rows, reserve inventory, make test writes, start migrations, seed data, or publish events. Apply the [migrations](ef-core.md) and [runtime grants](../scripts/database-runtime-grants.sql) separately before admitting a new release. The checks are a sample of the runtime contract. They cannot prove every migration, permission, lock or future transaction will succeed.

The health service supplies a three-second cancellation budget to PostgreSQL open and query operations. Driver cancellation and cleanup can add latency. Failed responses use generic Problem Details without the host, database, SQL or exception text.

The API commits orders to PostgreSQL with a transactional outbox. A RabbitMQ outage delays dispatch and projections. Redis is an optional catalog accelerator with database fallback. Identity discovery affects new logins and token refresh, while locally validated tokens can still work with cached keys. Monitor those paths independently. The public frontend and anonymous demo have separate delivery paths.

The Worker has no HTTP listener. Monitor its process and restart policy separately from its [job duration, outbox age, probe availability, consumer failures and dead letters](metrics.md). A successful API probe cannot establish that a particular handler is consuming or that analytics have caught up. Worker readiness in a scheduler does not itself pause RabbitMQ delivery. Use the existing backoff and shutdown behavior, and investigate accumulating pending work.

## Inspect locally

Set up the API's [local configuration](local-configuration.md) and start [PostgreSQL](local-postgresql.md) to see a healthy readiness result. Run the API from the repository root.

```powershell
$env:DOTNET_ENVIRONMENT = 'Development'
dotnet run --project src/RetailFlow.Api/RetailFlow.Api.csproj --no-launch-profile -- --urls http://127.0.0.1:5080
```

In another PowerShell terminal, inspect the status codes and JSON bodies. Use any browser on the same machine to open the OpenAPI URL.

```powershell
curl.exe -i http://127.0.0.1:5080/health/live
curl.exe -i http://127.0.0.1:5080/health/ready
curl.exe -i http://127.0.0.1:5080/openapi/v1.json
```

If you stop local PostgreSQL, repeat the two probes. Expect `200` from liveness and `503` from readiness until the database is available again. The readiness response includes the normal correlation ID and no connection or exception details.

## Deploy the probes

Use `/health/live` for restart decisions and `/health/ready` for traffic admission. Configure `Readiness__AllowedNetworks__0` and subsequent indexed entries with the CIDRs of your operations probe peers. The deployed allowlist starts empty, and requests outside it receive `403` before database access. The check uses the connection peer address. Keep the readiness routes off public ingress, especially if an ingress proxy shares a network with the probes. [ASP.NET Core health checks](https://learn.microsoft.com/aspnet/core/host-and-deploy/health-checks?view=aspnetcore-10.0)

For example, if the probes connect from `10.42.0.0/24`, set `Readiness__AllowedNetworks__0=10.42.0.0/24`. Use `Production` or the deployment's environment for the hosted app. `/openapi/v1.json` returns `404` outside Development. [ASP.NET Core OpenAPI documentation](https://learn.microsoft.com/aspnet/core/fundamentals/openapi/aspnetcore-openapi?view=aspnetcore-10.0)

### Cloud failure behavior

For Kubernetes, use an HTTPS startup probe on `/health/live` with enough attempts for cold startup, then run separate HTTPS liveness and readiness checks. A five-second readiness timeout gives the database check room to cancel. For example, poll readiness every ten seconds with two consecutive failures and one success, and poll liveness every 15 seconds with three failures. Tune those example values to measured startup and drain times. Keep all probes combined below the per-peer probe budget (default 120 per minute), including replicas sharing a proxy. [Kubernetes probe behavior](https://kubernetes.io/docs/concepts/workloads/pods/probes/) and [configuration](https://kubernetes.io/docs/tasks/configure-pod-container/configure-liveness-readiness-startup-probes/).

| Observation | Deployment effect and response |
| --- | --- |
| Startup has not succeeded | Kubernetes defers periodic liveness and readiness checks. Repeated startup failures can trigger a container restart. Check startup validation and listener configuration. |
| Live `200`, ready `503` | After the failure threshold, ordinary Service traffic stops going to this Pod. It stays running and continues probing. A shared database outage can remove all replicas from service and stall a rollout. Restore database access, migrations or grants. Success readmits the Pod. |
| Repeated liveness timeout or failure | Kubernetes restarts the container according to its restart policy. Check deadlock, resource pressure, port and TLS configuration. Pointing liveness at the database check could restart every replica during one outage. |
| Ready `403`, transport `400`, or either probe `429` | Check the allowlist and peer address, HTTPS listener and probe frequency respectively. A load balancer sees an unsuccessful probe even when the database is healthy. Keep public ingress away from readiness. |
| Graceful stop | While the API can still respond, readiness returns `503` and liveness stays `200`. Allow for load-balancer propagation and in-flight work in the termination grace period. Later requests can encounter a closed socket. |

If a managed platform has a single health target, check whether it removes traffic, replaces instances, or does both before selecting a path. Use readiness for traffic routing and process responsiveness for restart decisions. Some providers require a separate process supervisor to make this split.

## Verify with disposable dependencies

From the repository root, clear external service overrides and use Docker for the PostgreSQL and broker integration fixtures. The disconnect test interrupts a disposable database connection and verifies recovery without restarting the API.

```powershell
dotnet test tests/RetailFlow.IntegrationTests -c Release --filter "FullyQualifiedName~HealthAndOpenApiTests|FullyQualifiedName~LivenessTests|FullyQualifiedName~PostgreSqlReadiness|FullyQualifiedName~DatabaseDisconnectFailsClosed|FullyQualifiedName~RestrictedInfrastructureAccounts"
```

The HTTP tests exercise both aliases, trusted and rejected peers, unavailable optional services, startup and drain, a missing database registration, cancellation and opaque errors. Database tests check empty and migrated schemas, read-only sessions and least-privilege runtime roles. Confirm the real probe peer and protocol in staging before rollout. Watch the platform's ready replica count and restart count separately.