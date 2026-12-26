# GitHub Actions staging deployment

An approved merge into `main` can run [Deploy backend to Azure staging](../.github/workflows/deploy-staging.yml). An authorized operator can also dispatch it from current `main`. Both routes require the full [CI workflow](../.github/workflows/ci.yml) to pass on that exact commit. Forks and other branches never reach publication or Azure. Repository `RETAILFLOW_STAGING_ENABLED` must be `true` for either route. Keep it unset until the controls below are in place.

## Release sequence

1. Run the required repository, build, unit, integration, frontend and dependency checks in the reusable CI workflow. The publication job depends on its success.
2. After registry approval, build Linux amd64 API, Worker, migration and smoke images from the same commit. Generate the reviewed EF SQL and manifest offline, test the API's staging TLS configuration and scan all four images. The publisher refuses existing tags, verifies registry digests and locks the SHA tags and manifests. The staging job consumes digest references from that same run.
3. At the staging approval gate, review the `staging-release-<commit>-<attempt>` artifact for the SQL delta, ordered manifest, checksums, scanner results and registry publication receipt. Record a staging backup or restorable point and verify the new schema is compatible with the **running** API and Worker and with the staggered rollout. This pipeline supports compatible migrations. Use the separate maintenance-window procedure for DDL that needs traffic paused or both services stopped. [Migration compatibility and backup procedure](database-migration-deployment.md#backup-and-compatibility-gate)
4. Recheck that `main` still points to the reviewed commit. Verify the Azure subscription, private staging environment and named resources. Record the previous ready API and Worker revisions and image digests. Start the existing migration job with the exact release image and wait for that execution to report `Succeeded`. The job verifies the applied history and runtime grants. The Worker and API roll only after migration success. The workflow waits for each active candidate revision to become healthy.
5. Start the [post-deployment smoke job](post-deployment-smoke.md) inside the private staging VNet. It checks health, authentication and scoped catalog reads, cancels one reservation, confirms a second, and receives one unit to restore the fixture balance. It verifies the movement, outbox publication and expected worker receipts. The run summary records revisions, digests and execution identifiers. Restricted Azure logs retain the fictional order and movement IDs. The manual PKCE sign-in and logout checks remain in the [staging deployment runbook](staging-deployment.md).

GitHub serializes staging workflows and leaves an in-progress release running when a newer merge arrives. A newer queued run can supersede another pending run. An older reviewed commit that has since lost the tip check stops before Azure deployment. Coordinate interactive staging changes with the pipeline. [GitHub concurrency behavior](https://docs.github.com/en/actions/how-tos/write-workflows/choose-when-workflows-run/control-workflow-concurrency)

## One-time operator setup

1. Follow the [private staging runbook](staging-deployment.md). Provision the foundation and access first. Use the ACR generated in `rg-retailflow-staging` for this pipeline, including its publisher identity. Keep standalone publication out of this registry for pipeline releases to avoid preclaiming SHA tags. Do not change tag or manifest locks to reuse a SHA.
2. Configure `main` branch protection to require reviewed PRs and the existing `PR quality gate`. Under **Settings → Environments**, configure `registry-publication` and `staging` to allow only `main`, require independent reviewers, prevent self-review, and disable bypass where supported. Configure reviewers before federating either identity. Keep deployment disabled if those controls cannot be enforced. [GitHub deployment environment controls](https://docs.github.com/en/actions/how-tos/deploy/configure-and-manage-deployments/manage-environments)
3. Set the environment variables below using the [federation procedure](azure-deployment-identity.md). Use the least-privilege roles from `github-identity.bicep`. The staging identity can read its internal environment, read/update its two apps and read their revisions, and start and inspect only the two named jobs. It has no direct Key Vault secret read or registry write. App update and job start can run code with the target runtime's assigned credentials, so workflow and digest review are part of the security boundary. [Azure Container Apps job permissions](https://learn.microsoft.com/en-us/azure/container-apps/jobs#permissions)

| GitHub environment | Variables |
| --- | --- |
| `registry-publication` | `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID`, `AZURE_ACR_NAME`, `AZURE_ACR_RESOURCE_GROUP` |
| `staging` | `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID`, `AZURE_ACR_LOGIN_SERVER` |

### Smoke job identity and fixtures

Create a dedicated Auth0 confidential machine client for the **staging API audience**. Give it no Auth0 Management API permissions. Leave the browser SPA on its existing PKCE flow. Ask a verified staging Admin to use `POST /api/v1/admin/users` with the exact validated issuer and the client-credentials subject issued by Auth0, typically `<client-id>@clients`. Give it one `manager` membership at the isolated `RF-SMOKE` store with `RF-SMOKE-STOCK` at two on hand and none reserved. Create a second active fixture store outside that membership. Store the machine client secret only as `retailflow-staging-smoke-client-secret` in staging Key Vault. [Fixture and cleanup requirements](post-deployment-smoke.md) · [Auth0 client-credentials grant](https://auth0.com/docs/get-started/authentication-and-authorization-flow/client-credentials-flow/call-your-api-using-the-client-credentials-flow) · [RetailFlow access administration](api-contract.md#access-administration-and-operations)

Have the staging database and schema owners create the observer after the initial migration. Grant only the columns used for receipt verification. Use `\password retailflow_smoke` in an authenticated `psql` session over verified TLS and store the password as `retailflow-staging-smoke-db-password` in staging Key Vault. Keep the role outside the API, Worker, migrator and administrative roles.

```sql
CREATE ROLE retailflow_smoke LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION NOBYPASSRLS;
GRANT CONNECT ON DATABASE retailflow TO retailflow_smoke;
GRANT USAGE ON SCHEMA retailflow TO retailflow_smoke;
GRANT SELECT (order_id, event_id, event_type, store_id, published_at, quarantined_at)
  ON retailflow.outbox_events TO retailflow_smoke;
GRANT SELECT (event_id, consumer_name, processed_at)
  ON retailflow.processed_messages TO retailflow_smoke;
GRANT SELECT (id, store_id, event_id) ON retailflow.inventory_movements TO retailflow_smoke;
```

After publication, use the smoke digest from that run's receipt for initial job provisioning. On a first release, complete the initial private runtime setup from the reviewed release images, then provision the smoke job and staging federation while the deploy job waits for approval. Supply `apiCaPem` as a non-secret public CA PEM if the private API uses its own CA. The smoke job uses the environment's private IP and verifies the configured API hostname against the certificate. The GitHub runner uses Azure's control plane. Review the What-If output before applying either deployment.

```powershell
$rg = 'rg-retailflow-staging'
$smokeDigest = Read-Host 'Published staging-smoke digest without sha256:'
$apiName = Read-Host 'Private staging API hostname'
$issuer = Read-Host 'Exact staging Auth0 issuer'
$audience = Read-Host 'Staging API audience'
$clientId = Read-Host 'Staging smoke machine client ID'
$store = [guid](Read-Host 'Authorized fixture store UUID')
$otherStore = [guid](Read-Host 'Unauthorized fixture store UUID')
$product = [guid](Read-Host 'In-stock fixture product UUID')
$smokeParams = @("smokeDigest=$smokeDigest", "apiHostname=$apiName", "authIssuer=$issuer", "authAudience=$audience",
    "smokeClientId=$clientId", "storeId=$store", "otherStoreId=$otherStore", "productId=$product")
# If using a private issuing CA, add its PEM content as another non-secret apiCaPem parameter.
az deployment group what-if -g $rg --template-file deploy/azure/staging-smoke.bicep --parameters @smokeParams
az deployment group create -g $rg -n rf-staging-smoke --template-file deploy/azure/staging-smoke.bicep --parameters @smokeParams
az deployment group what-if -g $rg --template-file deploy/azure/github-identity.bicep --parameters githubEnvironment=staging
az deployment group create -g $rg -n rf-staging-federation --template-file deploy/azure/github-identity.bicep --parameters githubEnvironment=staging
```

Set `RETAILFLOW_STAGING_ENABLED=true` as a **repository Actions variable** only after branch protection, environment protection and registry federation are in place. Review configuration, the smoke fixture and staging federation before approving the first staging job. The staging pipeline never provisions cloud resources or promotes to demo.

## Diagnosis and retries

- **CI, build or scan failed.** Inspect the failing job and evidence. No migration or rollout should occur. Fix the issue in a reviewed commit.
- **Publication failed.** Check ACR for partial publication. Do not overwrite tags. Keep any published evidence and resolve the registry incident before releasing a new reviewed SHA.
- **Migration failed or timed out.** The apps stay on their previous revisions. Inspect the named execution and actual schema. A failure can leave a committed migration prefix. Do not retry until the schema and history are reconciled. A cancelled Actions run can leave an Azure job running. The next run checks existing job executions before starting a new one.
- **Revision or smoke failed.** Hold promotion and capture the named revisions, execution and fixture order IDs. Worker and API revisions update independently, so staging may be mixed or already updated. Stop intake if required. Follow the [application rollback runbook](application-rollback.md) and verify compatibility with the applied schema and queued events. Leave database restore and compensating operations to the [recovery runbook](runbook.md).
- **Rerun after successful publication.** Resolve the cause and [reconcile previous Azure work and smoke fixture inventory](post-deployment-smoke.md#recover-an-interrupted-run). Re-run the failed deployment job in the original Actions run to reuse its successful publication outputs, provided the SHA is still current `main`. A fresh dispatch or full rerun can hit existing SHA tags. A successful smoke restores its fixture stock and retains the audit trail.

## Verification

| Local check | Result |
| --- | --- |
| Actionlint 1.7.12 and `scripts/check-dependencies.ps1` | The staging and reusable CI workflows passed syntax and dependency pin validation. |
| Bicep 0.50.24 | The GitHub identity and staging smoke templates compiled. |
| `tests/ci/registry-publication.tests.ps1` and `tests/ci/staging-deployment.tests.ps1` | Simulated Azure checks passed for immutable publication, repeat rollout, image and private-environment validation, and failures during migration, rollout and smoke. |
| `tests/ci/migration-deployment.tests.ps1` | The rebuilt migration image passed the disposable PostgreSQL 18 rehearsal for backup restoration, all 20 migrations, retry and concurrency safeguards, and runtime grants. |
| Non-root smoke image and Trivy 0.77.0 | The image built and its shell parsed as UID 70. The initial scans found high and critical advisories in inherited BusyBox packages and the unused `gosu` binary. Both images passed the unchanged runtime policy after patching BusyBox and removing `gosu` from the final filesystem. The December 25, 2026 rescan reported one advisory per image and zero high or critical findings. |

Live GitHub approval enforcement, ACR operations, Azure role propagation and managed staging smoke remain to be verified on the first approved release.
