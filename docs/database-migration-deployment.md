# Database migration deployment

The API and Worker use restricted database logins and leave schema changes to a separate release job. API readiness checks the database and required schema. It does not apply migrations. In Azure, `rf-demo-migration` is a manual Container Apps job with one execution replica and no automatic retry. Run it before promoting the matching API and Worker images. [API probe behavior](local-health.md) · [Azure job configuration](../deploy/azure/workloads.bicep)

## Prepare a release

Use the approved release checkout and the repository's pinned EF tool. The preparation script checks for unrecorded model changes and generates forward-only idempotent SQL and the exact ordered migration IDs without connecting to a database. It also copies the runner checks and role grants and writes hashes for review.

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$context = Join-Path 'TestResults/azure-migration' ([Guid]::NewGuid().ToString('N'))
$release = git rev-parse HEAD
pwsh -NoProfile -File scripts/prepare-migration.ps1 -OutputDirectory $context
docker build -f deploy/azure/migration/Dockerfile -t "retailflow-migration:$release" $context
```

Review the SQL delta from the currently deployed migration ID, the generated full `migrations.sql`, `release-manifest.sql`, grant changes, and `review.sha256`. Recheck these hashes before building the approved image. Record the release commit, SQL review, image digest, and intended database FQDN. Publish the scanned migration image through the separately approved registry process and set `RETAILFLOW_MIGRATION_DIGEST` to its digest without the prefix. The API and Worker consume their own image digests. [EF SQL deployment guidance](https://learn.microsoft.com/en-us/ef/core/managing-schemas/migrations/applying) · [Registry access and digest evidence](container-registry.md)

## Backup and compatibility gate

1. Confirm the tenant, resource group, private PostgreSQL FQDN, database `retailflow`, latest applied migration and running revisions. Check the server major and extension availability against staging. Use the restricted `retailflow_migrator` login with a Key Vault password reference and `verify-full` TLS. Provision the role and schema owner separately. Keep the runtime identities on their restricted grants. [Azure identities and scopes](../deploy/azure/README.md)
2. Record a restorable pre-change UTC point. If it cannot be verified or needs separate retention, take a logical backup and record its checksum. The selected Azure Burstable tier does not support on-demand snapshots. Check backup retention and restore credentials. Rehearse restoring to a separate target and verify representative order and inventory data. For a new empty database, record that there is no existing business data to back up. [Azure backup and recovery procedure](azure-postgresql-recovery.md)
3. Review the lock and data rewrite impact and compatibility of **both** old and new API and Worker revisions with the target schema. Prefer expanding the schema, backfilling in bounded work, deploying compatible readers and writers, then removing obsolete schema only in a later approved release. Stage the upgrade from the deployed baseline. Test the old revision on the expanded schema if it needs to serve during migration or rollback. For incompatible DDL, stop intake and drain or stop both runtimes before migrating. A running Worker can continue to write even if API traffic is paused.

## Apply and verify

After approval, update the existing migration job to the reviewed image digest. Check the job points at the intended server. Start exactly one manual execution, save its name and inspect that execution until it succeeds. A failed or timed-out job blocks application promotion.

```powershell
$rg = '<approved staging or demo resource group>'
$job = 'rf-demo-migration'
az containerapp job start -g $rg -n $job
az containerapp job execution list -g $rg -n $job -o table
az containerapp job execution show -g $rg -n $job --job-execution-name '<name returned at start>' -o table
```

The runner requires the dedicated login and database and rejects a schema populated without EF history. A database-scoped advisory lock prevents overlap between release runners. Keep this key stable. The runner requires the existing history to be a prefix of the reviewed manifest, applies EF SQL with stop-on-error and bounded lock and statement waits, checks exact resulting history, reapplies runtime grants, and checks representative privileges. All steps use one PostgreSQL session so the lock stays held until verification or process exit. The lock coordinates this runner only. Keep interactive DDL and other migration tools out of the deployment window. [PostgreSQL session advisory locks](https://www.postgresql.org/docs/18/functions-admin.html#FUNCTIONS-ADVISORY-LOCKS) · [PostgreSQL timeouts](https://www.postgresql.org/docs/18/runtime-config-client.html)

Record the execution result, final migration ID and count, and evidence for critical constraints and role grants. Use the [read-only PostgreSQL snapshot](postgresql-operations.md) to check migration IDs independently. Verify API readiness and a scoped read, Worker outbox and subscription health, and representative inventory/order behavior in staging. For rollouts with revision overlap, check both revisions against the same schema. [Operational readiness](operational-readiness.md)

## Stop on failure

Hold application promotion. Inspect the specific execution's restricted logs, current schema, and migration history. Each committed migration can remain applied if a later migration or the grant step fails. A timeout or failure does not establish rollback of the release as a whole. Do not alter migration history to force a retry. For lock contention, identify the blocker and coordinate a maintenance window with its owner. A stale or unknown history requires a release comparison and a reviewed correction. After diagnosis, a repeat of the same reviewed image is appropriate only when schema and history agree and all remaining steps are safe to run. Bounds and stop-on-error remain in place.

Use the [application rollback procedure](application-rollback.md) only after establishing compatibility with the resulting schema, stored data and queued events. Preserve failed execution evidence and keep writes paused if consistency is uncertain. For a destructive or inconsistent change, restore the approved backup to a new target, reconcile data and messaging, and use a separately approved cutover. Do not perform an automatic down migration or restore over the active database. [Failed migration triage](runbook.md#failed-migrations) · [Restore verification](postgresql-restore-test.md)

## Staging rehearsal

Run the release test from the repository root with Linux Docker, PowerShell 7.3+, and the pinned .NET SDK. It creates a private ephemeral PostgreSQL 18 environment with no host ports, uses a populated previous schema, verifies backup recovery, and tests migration failure and rerun behavior. It does not use any existing database.

```powershell
pwsh -NoProfile -File tests/ci/migration-deployment.tests.ps1
```

The disposable PostgreSQL 18.7 rehearsal passed. It restored a pre-release backup, rejected a competing migration session, and stopped on a conflicting DDL lock without changing migration history. After the lock was released, the upgrade verified all 20 migrations and the protected runtime grants. Re-running preserved a seeded store and the same history. The runner also refused a database with a synthetic future migration. The same rehearsal is now required by CI.

Hosted Azure staging was unavailable for this change. Before promoting to the hosted demo, follow the [staging runbook](staging-deployment.md) to repeat against approved Azure staging with its private DNS, server certificates, managed administrator privileges, Key Vault reference and actual runtime revisions. Keep that evidence with the release ticket.
