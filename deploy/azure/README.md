# Azure demo infrastructure configuration

The [Azure deployment plan](../../docs/azure-deployment-plan.md) covers sizing, provider selection, acceptance, and cleanup. This directory is the reproducible implementation of the Azure foundation and phased workload configuration. It is separate from the runtime source. Use one dedicated resource group per demonstration environment. Do not run deployment commands until that environment and its costs are approved.

For `rg-retailflow-staging`, use the [staging deployment runbook](../../docs/staging-deployment.md) and the two `*.staging.bicepparam` files. They use an internal environment, a private TLS endpoint, and staging-only secrets and identity settings. The instructions below apply to the hosted demo.

| File | Responsibility |
| --- | --- |
| [Foundation](foundation.bicep) | VNet, delegated subnets, private DNS, PostgreSQL and its database, Container Apps environment, ACR, Key Vault, workload identities, capped Log Analytics workspace, and Static Web Apps Standard. |
| [Budget](budget.bicep) | Monthly resource-group cost alerts at 50%, 80% and 100% actual and 100% forecast. Apply separately with the approved amount and recipient. [Cost review and cleanup](../../docs/azure-cost-review.md) |
| [Access](access.bicep) | Secret-scoped `Key Vault Secrets User` grants for the four identities. Run after the operator creates the seven secrets. |
| [GitHub identity](github-identity.bicep) | Separate federated identities for registry publication, staging and demo. See the [deployment identity guide](../../docs/azure-deployment-identity.md) for role scopes and repository settings. |
| [Workloads](workloads.bicep) | Manual database and topology jobs, then internal API and Worker runtimes after explicit promotion. A separate [link check](demo-link.bicep) gates demo HTTPS forwarding. Images use immutable digests. |
| [Migration image](migration/Dockerfile) | A non-root PostgreSQL client that applies reviewed SQL and runtime grants. The image contains no example or hosted seed data. |
| [Static Web Apps routes](staticwebapp.config.json) | Static public routes, browser login/callback routes, protected SPA entry points, and security headers. The `/api` proxy is supplied by Azure linking. See the [frontend release runbook](../../docs/frontend-deployment.md). |

## Naming, network, and limits

`rf-demo` names identify resources scoped to the group. A deterministic suffix derived from the group ID is used for the registry, vault, PostgreSQL server, static site, and log workspace. Moving to a different resource group changes those generated names. The example region is East US 2. Check SKU and region availability and reserve non-overlapping address space before applying. If the region changes, update both parameter examples and the Static Web Apps location independently.

The `apps` `/26` and `postgres` `/28` subnets are separately delegated. PostgreSQL disables public access and enforces TLS, with private DNS for the apps, jobs and approved operator. A third `/28` hosts the runtime Key Vault private endpoint and its DNS zone is linked to the VNet. Public Key Vault access and network bypass are disabled. Use a private runner to seed and rotate secrets. ACR Basic remains reachable from GitHub-hosted publishers with its admin account and anonymous pulls disabled. Workload identities have pull-only registry permissions and read only their assigned vault references through the platform. The API ingress targets port `8080`. Port `8081` serves platform probes and blocks business routes in hosted profiles. The Worker and jobs have no ingress. Auth0 discovery uses HTTPS and the Worker uses certificate-verified AMQPS to the approved RabbitMQ service. [Deployment security findings](../../docs/deployment-security-review.md)

The defaults are a Burstable database with 32 GiB and 14-day backup retention, API `0.5 vCPU / 1 GiB` and `0–1` replicas, Worker `0.25 vCPU / 0.5 GiB` and `1–1` replicas, and one replica per manual job with retry limit zero. The API and Worker get 40 seconds for shutdown. Storage autogrow and HA are disabled in this initial budget profile. Monitor storage and explicitly review expansion. The log workspace uses Microsoft Entra access, 30-day retention and a 0.2 GB daily cap. It receives Container Apps console and system logs and Key Vault audit events. Review diagnostic ingestion and any loss of signals at the cap. There is no Redis or additional telemetry service in this configuration.

The Burstable database uses Azure automated backups with geo-redundancy disabled. Follow the [Azure PostgreSQL recovery runbook](../../docs/azure-postgresql-recovery.md) to verify retention and rehearse a private point-in-time restore before relying on it.

## Apply in order after approval

Run from the repository root. Select the approved Azure subscription and pre-create the demo-only resource group. Use an approved bootstrap Key Vault **outside** that group containing `retailflow-postgres-bootstrap`. That source vault must allow ARM template deployment and the deploying principal must have the corresponding secret deployment permission. The [foundation parameters](foundation.demo.bicepparam) accept the source vault subscription ID, group and name through `RETAILFLOW_BOOTSTRAP_VAULT_SUBSCRIPTION`, `RETAILFLOW_BOOTSTRAP_VAULT_GROUP` and `RETAILFLOW_BOOTSTRAP_VAULT_NAME`. They ask ARM to resolve the sensitive parameter by reference. Keep bootstrap material out of source and command arguments. [Key Vault references in Bicep](https://learn.microsoft.com/en-us/azure/azure-resource-manager/bicep/key-vault-parameter)

### 1. Foundation and access

Review `what-if` output before each create command. The permission operator needs authority to assign roles at the managed resource scopes. Grant temporary write access to seed the new vault through the approved operator process, then remove that access when no longer needed.

```powershell
$rg = '<approved RetailFlow demo resource group>'
az deployment group what-if -g $rg --parameters deploy/azure/foundation.demo.bicepparam
# Run after reviewing the estimate, scope, and proposed resource changes.
az deployment group create -g $rg -n retailflow-foundation --parameters deploy/azure/foundation.demo.bicepparam
```

From the approved private VNet runner, verify that the runtime vault FQDN resolves to its private endpoint before writing any secrets. Use the database operator to run `scripts/database-roles.sql` on `retailflow`. Set distinct passwords for `retailflow_migrator`, `retailflow_api` and `retailflow_worker`. Confirm managed PostgreSQL supports the bootstrap role and ownership operations before handling data. Configure the selected external RabbitMQ service with a dedicated vhost, the topology operator identity, and the runtime permission patterns in `config/rabbitmq/permissions.json`. Its provider account is external to this template. The hosted Auth0 tenant also remains externally provisioned. [Infrastructure permissions](../../docs/infrastructure-access.md)

| Secret to create in the new vault | Consumer | Format or scope |
| --- | --- | --- |
| `retailflow-api-db` | API | Npgsql connection string using the private PostgreSQL FQDN, `retailflow` database, `retailflow_api` login and `SSL Mode=VerifyFull`. |
| `retailflow-worker-db` | Worker | Same private endpoint with distinct `retailflow_worker` credentials and `SSL Mode=VerifyFull`. |
| `retailflow-worker-amqp` | Worker | Provider AMQPS URI with encoded runtime credentials and the chosen vhost. |
| `retailflow-migration-password` | Migration job | Password for the previously provisioned `retailflow_migrator` role. The job supplies the FQDN, database, port, user and `verify-full` through libpq settings. |
| `retailflow-topology-amqp` | Topology job | Separate AMQPS URI authorized to create topology. |
| `retailflow-demo-api-tls-cert` | API | PEM certificate chain for the private HTTPS probe listener. |
| `retailflow-demo-api-tls-key` | API | Matching PEM private key. Keep it in the vault and the mounted secret volume. |

The migration runner uses libpq. Its password reference is separate from `retailflow-migration-db`, which the generic Npgsql maintenance binding helper uses. Verify database server trust against the supported Azure certificate chain. Bind only secret references into Container Apps, separate from the non-secret example parameters. Allow time for role grants to propagate before trying to pull images or resolve secrets. [Container Apps secret bindings](https://learn.microsoft.com/en-us/azure/container-apps/manage-secrets)

```powershell
az deployment group what-if -g $rg --template-file deploy/azure/access.bicep
az deployment group create -g $rg -n retailflow-access --template-file deploy/azure/access.bicep
```

The foundation and workload parameter files set `targetProfile` explicitly. Use the demo files only with `rg-retailflow-demo` and staging files only with `rg-retailflow-staging`. Direct template callers must supply that parameter. A mismatched group fails evaluation. Run `./tests/ci/cloud-security.tests.ps1 -Bicep <compiler-path>` to exercise the four parameter files offline with synthetic inputs before provider validation.

### 2. Build and initialize a release

Use the [immutable registry workflow](../../docs/container-registry.md) to build and publish the API and Worker images and retain their digests. Prepare the migration image from the same release checkout with the [migration deployment procedure](../../docs/database-migration-deployment.md). Review the generated SQL and manifest for the target PostgreSQL major and scan the migration image before its separate, approved publication. `$registry` is the `registryServer` output, and `$release` is the Git SHA.

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$release = git rev-parse HEAD
$migrationContext = "TestResults/azure-migration/$([Guid]::NewGuid().ToString('N'))"
pwsh -NoProfile -File scripts/prepare-migration.ps1 -OutputDirectory $migrationContext
docker build -f deploy/azure/migration/Dockerfile -t "$registry/retailflow-migration:$release" $migrationContext
```

Set `RETAILFLOW_DEMO_TLS_CERT_VERSION` and `RETAILFLOW_DEMO_TLS_KEY_VERSION` to the matching 32-character Key Vault version IDs before compiling the parameter file. Rotate them together, verify probes and retain previous versions for rollback. Staging retains its own environment inputs. Direct template callers now pass `tlsCertVersion` and `tlsKeyVersion` for either profile.

Set `RETAILFLOW_API_DIGEST`, `RETAILFLOW_WORKER_DIGEST`, and `RETAILFLOW_MIGRATION_DIGEST` to the 64-character SHA-256 digests from the registry, without the `sha256:` prefix. Set `RETAILFLOW_AUTH_ISSUER`, `RETAILFLOW_AUTH_AUDIENCE` and `RETAILFLOW_PROBE_CIDRS` to the approved public identity settings and verified private probe networks. Specify CIDRs as a comma-separated list without spaces. Set the optional `RETAILFLOW_ADMIN_MFA_CLAIM` to the verified Auth0 timestamp claim only when enabling approved Admin access. Keep the default `bootstrap` phase so only jobs are deployed before database and broker verification. [Hosted startup settings](../../docs/environments.md)

```powershell
$env:RETAILFLOW_DEPLOYMENT_PHASE = 'bootstrap'
az deployment group what-if -g $rg --parameters deploy/azure/workloads.demo.bicepparam
az deployment group create -g $rg -n retailflow-bootstrap --parameters deploy/azure/workloads.demo.bicepparam
az containerapp job start -g $rg -n rf-demo-migration
az containerapp job execution list -g $rg -n rf-demo-migration -o table
# Confirm success and validate migration history and grants before continuing.
az containerapp job start -g $rg -n rf-demo-topology
az containerapp job execution list -g $rg -n rf-demo-topology -o table
```

### 3. Bring up the verified runtime contract and release the frontend

After both jobs succeed, start with internal ingress. Startup and liveness must return 200 over HTTPS on port 8081. Readiness must return 200 from the approved private probe peers with the database available. No business traffic is accepted on the probe port. Port 8080 rejects forwarded traffic in this phase. Bootstrap leaves existing runtimes untouched.

```powershell
$env:RETAILFLOW_DEPLOYMENT_PHASE = 'verified-internal'
az deployment group what-if -g $rg --parameters deploy/azure/workloads.demo.bicepparam
az deployment group create -g $rg -n retailflow-internal --parameters deploy/azure/workloads.demo.bicepparam
```

For an approved first link, confirm the group is exactly `rg-retailflow-demo`. Set `RETAILFLOW_DEPLOYMENT_PHASE=link-demo` and repeat the preceding what-if and create commands with a unique deployment name. External Container Apps ingress requires HTTPS and targets only port 8080. No trusted peers are set. Confirm anonymous business requests still fail with 400 before linking. Do not reuse this transition on a serving revision.

1. In the Standard Static Web App created by the foundation, select **APIs → Production** and link `rf-demo-api`. Keep the Azure Static Web Apps (Linked) provider installed by the link. Verify its client ID against the intended site, enable platform authentication, require HTTPS, choose **Return401** or **Return403**, remove exclusions and disable other providers. Verify direct requests stop at the gateway.
2. Set `RETAILFLOW_DEMO_LINK_NAME` to the linked backend child resource name. Verify the immediate proxy's private socket addresses and single overwritten `X-Forwarded-Proto: https` on the approved platform. Set `RETAILFLOW_DEMO_INGRESS_PROXY_CIDRS` to comma-separated dedicated peers, preferably /32 or /128. The API rejects broader than /24 or /120 and permits loopback only as an exact address. Never trust a shared subnet, the probe allowlist by analogy, or a client-reported address. If the peer cannot be isolated and proven, stop.
3. Set `RETAILFLOW_DEPLOYMENT_PHASE=linked-demo`. Repeat what-if and create with a unique name. The nested module reads the existing link and authentication policy before supplying peers to the revision. The operator needs read access to both resources. Missing evidence or unsafe policy blocks promotion. Keep this phase for subsequent linked deployments.
4. Run the [frontend preflight](../../docs/frontend-deployment.md) from outside the VNet before upload. Verify Auth0 bearer forwarding, store restrictions and direct-origin denial. Monitor link and policy drift between releases. On failure, restrict ingress to internal, restore `verified-internal` without peers and verify denial before unlinking.

[Static Web Apps link](https://learn.microsoft.com/en-us/azure/static-web-apps/apis-container-apps) · [Container Apps authentication policy](https://learn.microsoft.com/en-us/azure/templates/microsoft.app/2025-07-01/containerapps/authconfigs)

## Local validation and hosted evidence

Build the templates with `az bicep build --file deploy/azure/foundation.bicep --stdout`, repeating for `access.bicep` and `workloads.bicep`. For parameter compilation, set synthetic identifiers and build the example files with `bicep build-params`. A compiler pass does not establish SKU availability, RBAC propagation, managed service connectivity or a successful hosted run. Record those results, the new recovery point, and the approved digests during the [deployment acceptance](../../docs/azure-deployment-plan.md#acceptance-and-cleanup). Use the same cleanup procedure for external RabbitMQ billing and secrets recovery.

Bicep 0.50.24 compiled the workload, link guard and related infrastructure with all four parameter files offline. The generated ARM definitions passed checks for private database networking, the bootstrap secret reference, manual jobs, conditional runtime deployment, ingress and probe separation, Worker scaling, and per-secret grants. The frontend build contained all configured rewrite targets. The migration image applied all 20 migrations and runtime grants twice against disposable PostgreSQL 19 as the restricted migrator. That migration rehearsal used an isolated bridge without TLS. The later [demo API smoke](../../tests/ci/api-container.tests.ps1) used TLS with VerifyFull and checked readiness before and after initialization. Managed PostgreSQL version and TLS compatibility, Azure provider validation, and live routing remain hosted acceptance checks. No Azure resources were created.
