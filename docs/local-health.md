# Health probes and local OpenAPI

| Endpoint | Success | Dependency failure | Access |
| --- | --- | --- | --- |
| `/health/live` | `200` with `{"status":"ok"}` when the API responds | Liveness stays healthy during a dependency outage | Public |
| `/health/ready` | `200` with `{"status":"ok"}` after PostgreSQL answers the probe | `503` Problem Details with code `service-unavailable` | Local loopback in Development, allowlisted operations networks in deployed environments |
| `/openapi/v1.json` | Generated OpenAPI document for the current API | The document is generated from endpoint metadata | Local loopback in Development. The route is absent in other environments. |

The versioned paths `/api/v1/health/live` and `/api/v1/health/ready` have the same behavior. Readiness uses the API's configured PostgreSQL credentials to execute `SELECT 1` within a three-second health-check timeout. The query leaves database state untouched. Startup option validation still runs when the API boots. RabbitMQ and optional Redis can be stopped while the API serves database-backed requests. Apply schema migrations separately as they become available.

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
