# Application image rollback

Restore the last verified API and Worker image pair by digest. RetailFlow stages both apps in Azure Container Apps single-revision mode. The rollback submits the previous images as new revisions using the current templates, including the current identity, secret references, ingress, probe and resource settings. An inactive revision is useful evidence for locating an image digest. Copying or reactivating its old configuration can also bring back settings that are no longer valid. [Azure Container Apps revision behavior](https://learn.microsoft.com/en-us/azure/container-apps/revisions)

Use the matching original release receipt for both images. If the record has locked Git SHA tags, resolve each to its digest in the approved ACR and compare the result with that receipt. Keep those digests available and protected from deletion while the release can be a rollback target. The staging deployment summary records the previous ready revisions and their immutable images before it starts the release migration. Copy the previous known-good pair and its smoke evidence to the release record. [Immutable image retention](container-registry.md)

## Decide whether application rollback is safe

1. Confirm the active incident and affected environment. Freeze competing staging deploys, migration executions and configuration changes. Preserve current revision, migration, Worker, outbox and broker evidence. Pause intake or background writers if it is unsafe to keep serving during diagnosis.
2. Review the **currently applied** migrations and actual schema using an approved read-only PostgreSQL observer. Check the last good API and Worker against that schema, existing rows, current database grants and current runtime configuration. Ensure their writes still meet new constraints and neither component misinterprets changed data or states. Confirm the old Worker can handle pending and replayed event types and versions, including messages already committed by the newer API. The rollback runs Worker first and then API, so approve the mixed pair during the transition as well.
3. Record the tested image pair, exact current EF migration history, compatibility evidence, and the agreed action in the change record. Consider a safe additive change only after verifying representative behavior on the expanded schema. A dropped or renamed column, changed constraints, a destructive backfill, or an incompatible message version or permission change can make the previous image unsafe even if a container starts. Hold rollback for unknown or incompatible changes. Use a reviewed forward fix or a separately authorized recovery plan. [EF Core deployment and rollback caveats](https://learn.microsoft.com/en-us/ef/core/managing-schemas/migrations/applying) · [RetailFlow migration recovery](database-migration-deployment.md#stop-on-failure)

Rolling back an application image leaves the schema, committed business data, applied EF history, outbox and broker state in place. The rollback command has no migration step. Its PostgreSQL checks compare the exact ordered migration IDs with the reviewed history and refuse to proceed if the migration runner holds the schema lock. Each check releases its short transaction lock after reading. Keep the release freeze in effect for the whole operation. Matching history alone does not establish schema or messaging compatibility. A migration might have irreversible data changes or a committed prefix after failure. Never infer database rollback from an app revision change, execute `Down` automatically, edit migration history, purge queues, or restore over the active database. [Database backup and restore](postgresql-backups.md)

## Staging drill

Use approved staging, its private runner, and a clean `RF-SMOKE` fixture. Start from healthy release A. Capture its image digests and smoke evidence. Deploy reviewed release B through the [normal staging pipeline](staging-deployment-pipeline.md). A useful drill uses a reviewed expand-only schema change demonstrated to work with both releases and both mixed component pairs. Record B's migration history, a fictional store/order identifier that must survive, balances, and current broker/outbox state before rehearsing rollback. Use a release window where nobody is modifying the smoke fixture.

Run PowerShell 7.3+ with Azure CLI, the Container Apps extension and PostgreSQL 17+ `psql` on the private runner. The operator needs the scoped staging app/job permissions and permission to inspect manifests in the staging ACR. Use an approved database observer with `CONNECT`, schema `USAGE` and `SELECT` on `retailflow.__ef_migrations_history`. Store its credentials in a protected `PGPASSFILE` or existing approved PostgreSQL credential mechanism. Use verified TLS and keep credentials out of the plan, terminal output and release artifacts.

### Prepare the reviewed plan

Use the immutable references from the approved receipts. The `observed` images describe the current desired API and Worker templates. They may differ if the forward rollout partially completed. The `target` images are the known-good pair chosen by the reviewer. Attach the compatibility test results and migration review to the change record. The JSON used by the script contains operational metadata. Keep it with the restricted release record.

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$subscription = [guid](Read-Host 'Approved staging subscription ID')
$rg = 'rg-retailflow-staging'
$registry = Read-Host 'Staging ACR login hostname'
$observer = Read-Host 'Approved history observer username'
az account set --subscription $subscription
$pgHost = az containerapp job show -g $rg -n rf-demo-migration `
    --query "properties.template.containers[0].env[?name=='PGHOST'].value | [0]" -o tsv
$api = az containerapp show -g $rg -n rf-demo-api --query 'properties.template.containers[0].image' -o tsv
$worker = az containerapp show -g $rg -n rf-demo-worker --query 'properties.template.containers[0].image' -o tsv
$pg = "host=$pgHost port=5432 dbname=retailflow sslmode=verify-full sslrootcert=system connect_timeout=5"
$history = @(psql $pg -X -qAtw -U $observer -v ON_ERROR_STOP=1 `
    -c 'SELECT "MigrationId" FROM retailflow.__ef_migrations_history ORDER BY "MigrationId" COLLATE "C";')
$plan = [ordered]@{
    changeRecord = Read-Host 'Approved change record ID containing rollback compatibility evidence'
    postgresHost = $pgHost
    migrationHistory = $history
    observedApiImage = $api
    observedWorkerImage = $worker
    targetApiImage = Read-Host 'Approved previous API registry/repository@sha256 reference'
    targetWorkerImage = Read-Host 'Approved previous Worker registry/repository@sha256 reference'
}
$smoke = Read-Host 'Approved current staging-smoke registry/repository@sha256 reference'
New-Item -ItemType Directory -Force TestResults/rollback | Out-Null
$planPath = "TestResults/rollback/$([guid]::NewGuid().ToString('N')).json"
$plan | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $planPath
$arguments = @{ SubscriptionId = $subscription; RegistryHost = $registry; RollbackPlan = $planPath;
    DatabaseObserver = $observer; SmokeImage = $smoke }
```

### Preview, apply, and verify

Run the preview first. It checks the private staging environment, current bound apps and jobs, idle migration/smoke jobs, reviewed image pair, exact live schema history and availability of all three requested digests. It starts no jobs and changes no images. If a different release has started or an image is missing, stop and reconcile with the operator before updating the plan.

```powershell
./scripts/deploy-staging.ps1 @arguments -Preview
# After the preview and reviewed approval pass:
./scripts/deploy-staging.ps1 @arguments
```

The actual rollback checks schema again between the two revisions and before and after the private staging smoke. It updates Worker, waits for its ready revision, updates API, then starts only the [post-deployment smoke job](post-deployment-smoke.md). That job writes only to the isolated smoke fixture and restores its balance. A failed rollout does not change the schema or automatically reverse the successful part of the app update. Inspect both desired and ready revisions if only one workload changed. The same plan can be retried after investigation while both current images remain among the two reviewed pairs and the schema stays unchanged.

Inspect the active revisions and smoke execution history. For a partial rollout, compare the active image with each app's desired image using the plan capture commands above. [Azure revision commands](https://learn.microsoft.com/en-us/cli/azure/containerapp/revision) · [Azure job execution commands](https://learn.microsoft.com/en-us/cli/azure/containerapp/job/execution)

```powershell
foreach ($app in 'rf-demo-api', 'rf-demo-worker') {
    az containerapp revision list -g $rg -n $app `
        --query '[?properties.active].{revision:name,health:properties.healthState,image:properties.template.containers[0].image}' -o table
}
az containerapp job execution list -g $rg -n rf-demo-staging-smoke --query '[].{execution:name,status:properties.status}' -o table
```

Record these drill results before resuming promotion.

- [ ] The new active and latest ready Worker and API revisions use A's exact retained digests. HTTPS readiness and liveness pass. Anonymous access is still rejected and scoped authenticated requests pass.
- [ ] No migration execution was started by the rollback. Compare B's exact ordered EF history and the saved fixture data with the read-only snapshots taken before rollback.
- [ ] The observed P187 smoke execution succeeded. Verify cancelled and confirmed order evidence, restored fixture stock, both Worker subscriptions and expected consumer receipts. Check alerts for a growing backlog, quarantine or dead-letter increase after rollback.
- [ ] Record observed Worker/API revisions and schema, rollback elapsed time from the first app update through successful smoke, and limitations. If returning to B for the drill, use a separately reviewed application-only plan with roles reversed or the normal approved forward release process.

## Verification evidence

- `pwsh -NoProfile -File tests/ci/staging-deployment.tests.ps1` exercises the deploy and rollback commands with simulated Azure and PostgreSQL responses, including digest restoration, preview, unchanged-schema checks, schema drift between workloads, unavailable images, stale plans, an active job and partial failure.
- `pwsh -NoProfile -File tests/ci/migration-deployment.tests.ps1` passed on disposable PostgreSQL 18.7. The restricted observer recovered the exact ordered list of 20 migrations and the same SQL exited with an error while a migration session held the advisory lock. The migration rehearsal also passed its backup restore, upgrade, retry and grant checks.
- On December 25, 2026, a disposable local Compose drill built the current release, added an unused nullable column and fictional store row, and restored only the previous API and Worker using their local Docker image IDs (`96ed5ae92e43` and `794753a6a017`). The same PostgreSQL and RabbitMQ containers stayed up. Read-only checks recovered all 20 ordered EF history entries and the fixture row after rollback. Before and after rollback, API liveness and readiness returned 200, a protected anonymous request returned 401, and the Worker verified database access and both RabbitMQ subscriptions. The drill cleaned up its isolated project and volumes.
- The local drill used Docker image IDs and local probes. The Azure drill still requires approved Azure access and a private staging runner. It must verify ACR digests, Azure revisions, authenticated business smoke and receipt evidence with the actual release pair.
