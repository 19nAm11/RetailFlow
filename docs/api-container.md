# RetailFlow API container

Build from the repository root with Docker running Linux containers. The API builds inside a digest-pinned .NET 10 SDK, restores against NuGet lock files, compiles in Release, and publishes without a native app host. Only the publish output enters the digest-pinned ASP.NET Core 10 Ubuntu Chiseled Extra runtime. It includes ICU and time-zone data and runs as UID and GID `1654`. The build context allowlists API sources and checked-in default settings. [Dockerfile](../deploy/Dockerfile) · [Build context rules](../deploy/Dockerfile.dockerignore)

```powershell
docker build --file deploy/Dockerfile --target api --tag retailflow-api:candidate .
pwsh -NoProfile -File tests/ci/api-container.tests.ps1
```

The existing `scripts/build-images.ps1` also builds this API target and the [standalone Worker image](worker-container.md).

## Runtime configuration

The image defaults to `Production` and container port `8080`. Supply `Database__ConnectionString`, `Authentication__Authority`, and `Authentication__Audience` at runtime. Set `Cors__AllowedOrigins__0` only when the browser uses a separate origin. Use the deployment secret store to inject sensitive values. The API uses a restricted runtime database login and expects migrations and runtime grants to have been applied separately. [Configuration reference](local-configuration.md) · [Infrastructure access](infrastructure-access.md)

Production requires HTTPS. The default HTTP listener rejects plain HTTP requests. Configure Kestrel with `Kestrel__Endpoints__Https__Url=https://+:8080`, mount its certificate read-only, and supply `Kestrel__Endpoints__Https__Certificate__Path` and any certificate password at runtime. Keep the mounted certificate readable by the runtime UID. If a proxy terminates public TLS, use TLS from the proxy to Kestrel unless a trusted forwarded-headers policy has been configured and verified separately. With a read-only root filesystem, provide writable temporary storage and a protected Data Protection key location for the application user. The smoke test uses `tmpfs` for both. A persistent key ring is needed when pagination cursors must survive restarts.

## Health strategy

Configure the deployment platform to probe the container over HTTPS. The Chiseled runtime has no shell or HTTP client, so the Dockerfile leaves probe execution to the platform.

| Probe | Path | Expected behavior |
| --- | --- | --- |
| Startup and liveness | `/health/live` | Returns `200` once the API responds. PostgreSQL and the identity provider are outside this check. |
| Readiness | `/health/ready` | Returns `200` only after startup and required database checks pass. Returns `503` when the database is unavailable and `403` when the socket peer is outside configured operations CIDRs. |

Set `Readiness__AllowedNetworks__0` and additional entries to the actual probe network and keep readiness off public ingress. Use liveness for restarts and readiness for traffic admission. [Probe configuration](local-health.md#deploy-the-probes)

## Verification

The Linux amd64 image built successfully on Docker Desktop. The smoke test verified the running process as `1654:1654` with a read-only root filesystem, all capabilities dropped, and new privileges disabled. With a temporary certificate mounted from outside the image, HTTPS liveness returned `200`. An allowlisted readiness probe returned `503` with PostgreSQL deliberately unavailable. Plain HTTP returned `400` with `https-required`. The test also confirmed that no SDK was installed, that `/app` contained only expected publish files, and that database, authentication, and Redis connection settings were empty in the image.

The existing three-image smoke test and all 52 selected health endpoint integration cases passed locally. The CI workflow now includes the API-specific smoke test after building the candidate images. The container rehearsal used synthetic settings and an unreachable database. It did not exercise an authenticated request or a hosted deployment.
