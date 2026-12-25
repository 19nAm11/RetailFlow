# RetailFlow operational readiness

**Reviewed 2026-12-25 UTC.** The local dependency stack, telemetry pipeline, and seeded PostgreSQL recovery are ready for an engineering handoff. The incoming engineer still needs to run the first-use sign-in smoke check. Cloud demo readiness remains open until the deployment owner verifies alert delivery, backup recovery, and cutover in that environment.

## Evidence

The review ran on Windows with Docker Engine 29.10.1, Docker Compose 5.8.1, .NET SDK 10.0.405, and Node.js 24.20.0. Database and broker rehearsals used the repository's pinned PostgreSQL 19.0 and RabbitMQ 4.4.2 images. All infrastructure changes were confined to disposable projects.

| Area | Result and evidence |
| --- | --- |
| Startup and shutdown | **Partial.** Rendered the local sign-in Compose configuration with the RabbitMQ metrics overlay. PostgreSQL and RabbitMQ became healthy on ephemeral loopback ports. Docker status and volume-preserving stop succeeded. The frontend type check and production build passed. The starting machine had no initialized local sign-in configuration. Full first-use certificate trust, Keycloak/Mailpit setup, Vite launch, and browser sign-in/logout were outside this rehearsal. [Startup and sign-in smoke](runbook.md#start-and-stop-normally) |
| Observability | **Pass for the local pipeline.** The collector smoke test verified API and Worker JSON logs and spans, an independent metric resource, dashboard authentication, and exclusion of synthetic private values. Both containers stopped and were removed. The combined Compose test confirmed the native broker exporter returned HTTP 200 on loopback. Alert delivery and retention at a deployed destination remain unverified. [Local observability](local-observability.md) · [RabbitMQ operations](rabbitmq-operations.md) |
| Backup creation | **Pass for the seeded logical backup.** The test created and listed a fresh custom-format archive and recorded its checksum. Backup creation took 0.357 seconds. No scheduled job, encrypted off-device copy, or managed snapshot was exercised. [Backup policy](postgresql-backups.md) |
| Restore and data consistency | **Pass for the seeded rehearsal.** The restore took 0.402 seconds, with 11.855 seconds total before cleanup. All 20 migration IDs and four validated inventory constraints matched. Representative records, four inventory balances, seven movements and USD 25.00 in confirmed sales matched the source. All five invariant counters were zero. The fixture has no pending reservation quantities or consumer receipts. The active demo database was untouched. [Restore test and limitations](postgresql-restore-test.md) |
| Error diagnostics | **Pass in integration tests.** The API error selection passed 72 tests. The separate process-output smoke check passed for API and Worker under both invalid and valid configuration scenarios. The runbook now describes which fields to capture and where to investigate `401`, `403`, expected stock `409`, and `5xx` responses. [Runbook diagnostics](runbook.md#health-checks-and-log-inspection) |
| Incident recovery | **Pass for the exercised scenarios.** The operational integration selection passed 77 tests covering health, RabbitMQ outage recovery, publisher and consumer crash recovery, and approved dead-letter or quarantine recovery. It includes rejection of mismatched replay approvals and payloads, and preserving the original delivery when replay cannot route. Earlier runbook checks verified the read-only migration history command. This review did not inject a migration failure or perform a cloud cutover. [Event recovery](event-recovery.md) · [Failed migration procedure](runbook.md#failed-migrations) |
| Documentation | **Pass for the reviewed handoff path.** The README links to the runbook. The runbook includes the real sign-in smoke command, status and correlation guidance, and the broker metrics command for the existing auth project. The RabbitMQ guide identifies the standalone project separately so an engineer can avoid a second broker on the same ports. |

## Open handoff items

| Priority | Gap | Evidence needed to close |
| --- | --- | --- |
| Before accepting the local handoff | First-use OIDC and browser startup was not rehearsed in this review. | The receiving engineer runs Setup, starts API, Worker and Web, and runs the sign-in smoke script. Record successful authorized navigation and logout, then stop each host and the auth project. [Local sign-in procedure](local-sign-in.md) |
| Before relying on cloud alerts | Threshold recommendations exist. No deployed alert rules, notification route, owner acknowledgement, or recovery notification were verified. | Assign an on-call owner. Run a controlled broker outage and database readiness failure in the target environment. Record warning, page, acknowledgement, and recovery delivery. [Operational alerts](operational-alerts.md) |
| Before relying on cloud recovery | The provider, schedule, retention controls, encryption key access, and measured recovery objectives have not been validated for a deployed demo. | Have the deployment owner verify a scheduled backup and restore it to a separate private target. Record recovery point and time, then verify runtime grants, readiness and a scoped API read. Include Keycloak recovery and reconcile RabbitMQ deliveries with outbox and receipts before any cutover. [PostgreSQL backup and recovery](postgresql-backups.md) |
| Before reusing production-like recovery timing | The logical rehearsal used a tiny fictional seed and did not cover a live backlog or real archives. | Repeat with a recent approved backup and its protected checksum, pending reservations and consumer history where available, and a source baseline. Keep the result in restricted operations storage. [Disposable restore test](postgresql-restore-test.md) |

## Reproduce the checks

Run from the repository root with Docker available. Stop any local dashboard using the documented loopback ports before running its smoke test. The backup rehearsal generates its own fixture if no archive is supplied. The two .NET selections overlap because several operational diagnostics live in `ApiErrorTests`.

```powershell
dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj -c Release --no-restore --filter 'FullyQualifiedName~HealthAndOpenApiTests|FullyQualifiedName~LivenessTests|FullyQualifiedName~OperationalLogs|FullyQualifiedName~OperationalMetrics|FullyQualifiedName~OpenTelemetry|FullyQualifiedName~OrderCommitsWhileRabbitMqIsStopped|FullyQualifiedName~WorkerCrashRecoveryTests|FullyQualifiedName~OrderAnalyticsProjectionTests'
dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj -c Release --no-build --filter 'FullyQualifiedName~ApiErrorTests'
pwsh -NoProfile -File tests/ci/operational-logging.tests.ps1
pwsh -NoProfile -File tests/ci/observability-smoke.tests.ps1
pwsh -NoProfile -File scripts/test-postgres-restore.ps1
npm --prefix frontend run build
```
