# Full local backend with Docker Compose

From the repository root, run Docker with Linux containers, Docker Compose 2.33.1 or newer, PowerShell 7.3 or newer, the repository's .NET SDK, and curl. The launcher restores the pinned EF tool to generate migration SQL offline. Both application images build from source inside Docker.

```powershell
pwsh -NoProfile -File scripts/local-backend.ps1 Start -Seed
pwsh -NoProfile -File scripts/local-backend.ps1 Status
pwsh -NoProfile -File scripts/local-backend.ps1 Verify
pwsh -NoProfile -File scripts/local-backend.ps1 Stop
```

`Start` generates unique local passwords and a loopback TLS certificate in the user's `RetailFlow/retailflow-backend` application data directory, outside the checkout. On Windows this is under `%LOCALAPPDATA%`. Keep this directory private and retain it while keeping the named database and broker volumes. The launcher uses the same project and credentials on subsequent runs. Use `-ProjectName retailflow-backend-<suffix>` and a free `-ApiPort` for a separate fixture. Run `Stop` before upgrading a running stack.

The API listens at `https://127.0.0.1:5543`. The launcher verifies TLS with the generated public PEM and leaves the OS trust store unchanged. PostgreSQL, RabbitMQ, and Redis have no host-published ports in this stack. The API retains JWT authorization. The default issuer placeholder supports backend health and anonymous-rejection checks. For authenticated requests, supply a real HTTPS issuer that the container can reach and the correct audience through `RETAILFLOW_BACKEND_AUTHORITY` and `RETAILFLOW_BACKEND_AUDIENCE`, then provision matching business identities. The fictional seed itself creates no hosted sign-in account. The existing [Keycloak sign-in stack](local-sign-in.md) remains available for the full browser workflow.

## Startup and readiness

1. Compose starts PostgreSQL and RabbitMQ and waits for their health checks. PostgreSQL and RabbitMQ persist state in project-scoped named volumes. The Worker joins the database and broker networks. The API joins the database and cache networks, with no listener exposed on the broker network.
2. The one-shot database job provisions restricted roles, applies migrations as the migrator, and reapplies runtime grants. The launcher provisions the restricted Worker broker identity after RabbitMQ is healthy. A separate topology job declares exchanges and queues with the development operator account.
3. With `-Seed`, the launcher marks the dedicated `retailflow_demo` database and runs the repository's guarded fixture only through the local database container. The seed populates fictional stores, products, inventory, and order history. Reruns preserve existing seeded edits. The seed refuses to mix fixtures into a populated database without its seed marker record. Omitting `-Seed` leaves a new schema empty and preserves any already-seeded data.
4. Compose waits for each runtime's initialization dependencies before starting the non-root API and Worker with read-only root filesystems and dropped capabilities. `Verify` checks HTTPS API liveness and peer-scoped database readiness, anonymous rejection, a successful Worker PostgreSQL sample, and live RabbitMQ subscriptions for both consumers. [Networking and troubleshooting](container-networking.md) · [API probes](api-container.md#health-strategy) · [Worker shutdown](worker-container.md#stop-and-verify)

## Optional profiles

```powershell
pwsh -NoProfile -File scripts/local-backend.ps1 Start -Seed -Redis -Observability
```

`-Redis` starts the ephemeral cache and configures it only on the API. API catalog requests still have PostgreSQL fallback. Redis is never authoritative for reservations. `-Observability` starts the collector and Aspire dashboard and enables HTTPS OTLP export from both runtimes through a private ingress network. The launcher gives the runtimes the generated collector's public certificate. The dashboard binds to loopback at `http://127.0.0.1:18888`. Retrieve its token-bearing login URL privately from the dashboard logs for this project. The collector intake has no published host port. Dashboard telemetry and the API's development cursor key ring are ephemeral. [Local observability conventions](local-observability.md)

When checking a fresh container deployment, allow a full metrics export interval of 60 seconds plus collector batching. Logs and traces can arrive sooner. The separate host-mode observability workflow sets a shorter interval. [OpenTelemetry metric export interval](https://opentelemetry.io/docs/specs/otel/configuration/sdk-environment-variables/#periodic-exporting-metricreader)

`Stop` stops the project with dependency-aware ordering and preserves the named volumes. Project credentials are development-only. Keep Compose configuration output and dashboard login links private. For deployment or migration failures, inspect service status and sanitized logs before retrying. [Incident runbook](runbook.md)

## Verification

Two fresh projects started successfully on Docker Desktop with Linux containers and Compose 5.8.1. The seeded project ran with Redis and the observability profile. The API returned `200` on both HTTPS probes and `401` on an anonymous protected request. The Worker sampled PostgreSQL and registered both RabbitMQ consumers. The fixture contained 20 applied migrations, 3 stores, 4 inventory rows, and 2 orders. Redis returned `PONG`, and the collector reported successful log and trace delivery to Aspire.

The default project started from empty volumes with only the four core services after initialization, and contained zero stores and orders. The seeded project was then stopped and restarted on the same volumes with both optional profiles off. The seed still had two orders and both API probes and Worker checks passed. This rehearsal covered the API and Worker startup boundary. Browser sign-in and authenticated order placement use the separate sign-in stack and were outside this check.
