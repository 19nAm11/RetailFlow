# RetailFlow staging deployment

## Read-only staging inspection

Use an approved subscription and an existing staging installation. The observer needs Reader on the staging environment, two apps and their revisions, and migration and smoke jobs including execution history. ACR host is the exact login server without a scheme. This command makes only management-plane GET requests. It fails on an in-progress rollout, unhealthy image, unverified job history, unexpected network exposure or role, TLS or identity configuration drift. A passing inspection alone cannot prove HTTP or message processing.

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$subscription = [guid](Read-Host 'Approved staging subscription ID')
$rg = 'rg-retailflow-staging'
$registryHost = Read-Host 'Approved staging registry login server'
./scripts/deploy-staging.ps1 -SubscriptionId $subscription -RegistryHost $registryHost -InspectOnly
foreach ($job in 'rf-demo-migration','rf-demo-topology','rf-demo-staging-smoke') {
    az containerapp job execution list --subscription $subscription -g $rg -n $job `
        --query '[].{execution:name,status:properties.status,start:properties.startTime,end:properties.endTime}' -o table
}
```

For the topology history above add read permission on the topology job. Match named executions to the release, including the successful migration and topology initialization. Provision the [smoke job and observer](staging-deployment-pipeline.md) before using this inspection. For a new installation, sections 1–3 require separate infrastructure and cost approval, a protected recovery point and reviewed digest and SQL records. A release operator needs the [staging role grants](azure-deployment-identity.md#trust-and-access-boundaries). Never grant those writes to the read-only observer.

## 4. Smoke-test authenticated order processing
Staging is a private pre-release environment in `rg-retailflow-staging`. It runs the Production configuration of the API and Worker with fictional business data and separate infrastructure. Keep this runbook and its evidence with the staging release ticket. Obtain environment and cost approval before deploying resources or opening network paths.

This is the initial provisioning and interactive verification procedure. For compatible releases after provisioning, use the [GitHub Actions staging pipeline](staging-deployment-pipeline.md).

## Manual prerequisites

- [ ] Identify the approved subscription, staging resource group and private runner. Give the runner DNS and network access to the staging VNet, the runtime Key Vault private endpoint, the staging PostgreSQL server and the API's private TCP endpoint. Reserve non-overlapping address space. The example uses `10.85.0.0/23` in East US 2. Confirm region, SKU and PostgreSQL major availability. [Deployment security verification](deployment-security-review.md#hosted-verification)
- [ ] Prepare a staging-only bootstrap vault and PostgreSQL admin password under `retailflow-staging-postgres-bootstrap`. Enable ARM secret deployment on that vault and grant the foundation operator the corresponding deploy permission. Restrict write and role-assignment permissions to the provisioning operators. [Azure bindings and roles](../deploy/azure/README.md)
- [ ] Provision a staging-only RabbitMQ service or isolated vhost with separate runtime and topology credentials. Confirm the AMQPS hostname, CA chain, port, vhost, permissions and allowed egress. The Worker account needs only its runtime resource patterns. [Broker permission definitions](../config/rabbitmq/permissions.json)
- [ ] Configure the staging Auth0 issuer, API audience, and approved staging PKCE client. Use exact callback, logout, and allowed web origins. Check that discovery reports the configured issuer verbatim. For a fresh staging database, use the audited operator bootstrap process with the verified Auth0 issuer and subject for the initial administrator. Configure the verified MFA claim before administrative API calls. Give a fictional staging Staff user `OrderWrite` in one smoke-test store and no access to a second existing store. Use authorized administration to set up the two stores and a dedicated product with available stock in the first store. Complete fixture provisioning after the apps start and before the smoke. [Hosted identity and bootstrap](oidc-authentication.md#hosted-demo-on-auth0) · [Account API contract](api-contract.md#authentication-and-authorization)
- [ ] Approve a private name such as `api.staging.example.internal`, issue a staging TLS certificate with that exact SAN, and install the issuing CA chain in the private runner's trust store. Prepare the certificate PEM and matching unencrypted PEM private key for vault import through the operator's secure channel. Keep key material out of the repository, terminal output and evidence. Use stable certificate and key version IDs together for each release.
- [ ] Review and scan the API, Worker, and migration images from the same release and copy or publish them to the **staging** registry. Resolve each to a SHA-256 digest. Record the Git SHA, digests, reviewer, target database, and staged backup or recovery point. [Registry workflow](container-registry.md) · [Migration review and recovery gates](database-migration-deployment.md)

## 1. Provision and bind staging

Run from the repository root with PowerShell 7.3+, Azure CLI with the `containerapp` extension, and a staging operator identity. Run each `create` only after reviewing the corresponding `what-if` in the approved subscription. The group must already exist. Use this exact group name so the templates select the private staging configuration.

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$subscription = [guid](Read-Host 'Approved staging subscription ID')
$rg = 'rg-retailflow-staging'
az account set --subscription $subscription
az group show --subscription $subscription -n $rg --query '{id:id, location:location}' -o json
$env:RETAILFLOW_STAGING_BOOTSTRAP_VAULT_SUBSCRIPTION = Read-Host 'Staging bootstrap vault subscription ID'
$env:RETAILFLOW_STAGING_BOOTSTRAP_VAULT_GROUP = Read-Host 'Staging bootstrap vault group'
$env:RETAILFLOW_STAGING_BOOTSTRAP_VAULT_NAME = Read-Host 'Staging bootstrap vault name'
az deployment group what-if -g $rg --parameters deploy/azure/foundation.staging.bicepparam
az deployment group create -g $rg -n rf-staging-foundation --parameters deploy/azure/foundation.staging.bicepparam --query properties.outputs -o json

$foundation = az deployment group show -g $rg -n rf-staging-foundation --query properties.outputs -o json | ConvertFrom-Json
$pgHost = $foundation.postgresHost.value
$vault = $foundation.vaultName.value
$aca = az containerapp env show -g $rg -n rf-demo-aca -o json | ConvertFrom-Json
if ($aca.properties.vnetConfiguration.internal -ne $true -or $aca.properties.publicNetworkAccess -ne 'Disabled') {
    throw 'Staging requires an internal Container Apps environment with public access disabled.'
}
$aca.properties.staticIp
```

Have the DNS operator point the approved staging API name to the internal environment IP printed above and verify resolution from the runner. A TCP listener on port `8443` forwards the TLS connection to Kestrel on `8080`. The app-level setting called **external** means reachable from the connected VNet because the environment has an internal load balancer. The TCP path preserves TLS end to end. The platform probes the container directly over HTTPS on port `8081`, which ingress does not publish. The API and Worker each run one replica. The Worker has no ingress. [Azure ingress and VNet reachability](https://learn.microsoft.com/en-us/azure/container-apps/ingress-how-to) · [Private DNS guidance](https://learn.microsoft.com/en-us/azure/container-apps/private-endpoints-with-dns) · [Container Apps probes](https://learn.microsoft.com/en-us/azure/container-apps/health-probes)

From the private runner, initialize the database roles using PostgreSQL 17+ `psql`. Set unique passwords for the three roles interactively with `\password retailflow_api`, `\password retailflow_worker`, and `\password retailflow_migrator`. Confirm PostgreSQL public access is disabled and the runner resolves the private FQDN. The DB administrator is used for provisioning only. [Restricted role setup](infrastructure-access.md)

```powershell
$pg = "host=$pgHost port=5432 dbname=retailflow sslmode=verify-full sslrootcert=system connect_timeout=10"
psql $pg -X -W -U rf_pg_operator -v ON_ERROR_STOP=1 -f scripts/database-roles.sql
psql $pg -X -W -U rf_pg_operator
```

The secret operator creates these secrets in `$vault`, the staging vault returned by the foundation deployment. Confirm the vault, DB hostname, broker endpoint and Auth0 values are unique to the staging deployment before applying the access template. [Container Apps Key Vault references and secret volumes](https://learn.microsoft.com/en-us/azure/container-apps/manage-secrets)

| Key Vault entry | Value and reader |
| --- | --- |
| `retailflow-api-db` | Private staging FQDN, `retailflow`, login `retailflow_api`, `SSL Mode=VerifyFull`. API only. |
| `retailflow-worker-db` | Same private FQDN, login `retailflow_worker`, `SSL Mode=VerifyFull`. Worker only. |
| `retailflow-worker-amqp` | Certificate-verified `amqps://` URI with the encoded staging vhost and runtime credentials. Worker only. |
| `retailflow-topology-amqp` | Separate `amqps://` URI for the same staging vhost with topology privileges. Topology job only. |
| `retailflow-migration-password` | Password of the staging `retailflow_migrator` login. Migration job only. |
| `retailflow-staging-api-tls-cert`, `retailflow-staging-api-tls-key` | Matching certificate and private key PEM values. API only, mounted as files. Deploy both version references together when rotating, then roll or restart the API revision and recheck TLS and readiness. |

```powershell
az deployment group what-if -g $rg --template-file deploy/azure/access.bicep
az deployment group create -g $rg -n rf-staging-access --template-file deploy/azure/access.bicep --query properties.provisioningState -o tsv
```

## 2. Run migration and broker jobs

Allow identity grants to propagate before starting a job. Enter only public identity settings, bare digests and certificate version IDs. Use the verified staging platform probe source CIDRs with no spaces, wildcard or full-internet range. Set `RETAILFLOW_STAGING_ADMIN_MFA_CLAIM` to the verified staging Auth0 MFA timestamp claim name if the operator needs administrative API access. The API denies administrative operations when the required MFA assurance is missing. Use the private smoke runner for API verification.

```powershell
$env:RETAILFLOW_STAGING_API_DIGEST = Read-Host 'Approved API SHA-256 digest (64 hex characters)'
$env:RETAILFLOW_STAGING_WORKER_DIGEST = Read-Host 'Approved Worker SHA-256 digest (64 hex characters)'
$env:RETAILFLOW_STAGING_MIGRATION_DIGEST = Read-Host 'Approved migration SHA-256 digest (64 hex characters)'
$env:RETAILFLOW_STAGING_AUTH_ISSUER = Read-Host 'Staging HTTPS issuer, including its exact trailing slash if present'
$env:RETAILFLOW_STAGING_AUTH_AUDIENCE = Read-Host 'Staging API audience'
$env:RETAILFLOW_STAGING_PROBE_CIDRS = Read-Host 'Verified private probe peer CIDRs'
$env:RETAILFLOW_STAGING_TLS_CERT_VERSION = Read-Host 'Staging TLS certificate secret version ID'
$env:RETAILFLOW_STAGING_TLS_KEY_VERSION = Read-Host 'Staging TLS key secret version ID'
$issuer = $env:RETAILFLOW_STAGING_AUTH_ISSUER
if (([uri]$issuer).Scheme -ne 'https') { throw 'The staging issuer must use HTTPS.' }
$discovery = Invoke-RestMethod "$($issuer.TrimEnd('/'))/.well-known/openid-configuration" -MaximumRedirection 0 -TimeoutSec 15
if ($discovery.issuer -cne $issuer) { throw 'Staging OIDC discovery issuer mismatch.' }

$env:RETAILFLOW_STAGING_DEPLOYMENT_PHASE = 'bootstrap'
az deployment group what-if -g $rg --parameters deploy/azure/workloads.staging.bicepparam
az deployment group create -g $rg -n rf-staging-bootstrap --parameters deploy/azure/workloads.staging.bicepparam --query properties.provisioningState -o tsv

$migration = az containerapp job start -g $rg -n rf-demo-migration --query name -o tsv
az containerapp job execution show -g $rg -n rf-demo-migration --job-execution-name $migration --query '{name:name,status:properties.status}' -o json
```

Repeat `execution show` for that execution until terminal. Require `Succeeded`, then verify the exact migration history against the reviewed manifest and retain its final ID and count. Use an approved staging observer with `CONNECT`, schema `USAGE` and `SELECT` on the history, outbox and consumer receipt tables only. The migration job independently checks the restricted runtime grants before it exits. Repeat the next `execution show` for the topology job and require `Succeeded` before starting the apps. [Job execution CLI](https://learn.microsoft.com/en-us/cli/azure/containerapp/job/execution)

```powershell
psql $pg -X -W -U '<approved staging observer>' -v ON_ERROR_STOP=1 -c 'SELECT "MigrationId" FROM retailflow.__ef_migrations_history ORDER BY "MigrationId";'
$topology = az containerapp job start -g $rg -n rf-demo-topology --query name -o tsv
az containerapp job execution show -g $rg -n rf-demo-topology --job-execution-name $topology --query '{name:name,status:properties.status}' -o json
```

## 3. Start and verify the services

Run from the same configured Azure session. Recheck that this environment is internal, the job executions succeeded, and the configured images and staging bindings match the release record. During upgrades, pause intake or stop both runtimes first when schema compatibility requires it. An incremental `bootstrap` deployment leaves existing apps in place.

```powershell
foreach ($execution in @(@{ job = 'rf-demo-migration'; name = $migration }, @{ job = 'rf-demo-topology'; name = $topology })) {
    $status = az containerapp job execution show -g $rg -n $execution.job --job-execution-name $execution.name --query properties.status -o tsv
    if ($status -ne 'Succeeded') { throw "$($execution.job) has not succeeded." }
}
$env:RETAILFLOW_STAGING_DEPLOYMENT_PHASE = 'verified-internal'
az deployment group what-if -g $rg --parameters deploy/azure/workloads.staging.bicepparam
az deployment group create -g $rg -n rf-staging-runtime --parameters deploy/azure/workloads.staging.bicepparam --query properties.provisioningState -o tsv

foreach ($app in 'rf-demo-api', 'rf-demo-worker') {
    $revision = az containerapp show -g $rg -n $app --query properties.latestRevisionName -o tsv
    az containerapp revision show -g $rg -n $app --revision $revision --query '{revision:name,health:properties.healthState,running:properties.runningState}' -o json
    az containerapp replica list -g $rg -n $app --revision $revision --query '[].{replica:name,ready:properties.containers[].ready}' -o json
}
az containerapp logs show -g $rg -n rf-demo-worker --type console --tail 40
```

Require the deployed API revision and replica to be healthy and ready. This exercises the direct HTTPS readiness probe and its required PostgreSQL checks. Investigate readiness failures using restricted platform logs and measured probe-source ranges before changing any CIDR. Check the Worker startup for both RabbitMQ consumers. A ready API and a running Worker are separate signals. Verify the receipts below before accepting the release.

## 4. Smoke-test authenticated order processing

For the repeatable post-deployment smoke, use the [private staging smoke job](post-deployment-smoke.md). The interactive procedure below verifies a human PKCE session during initial provisioning. Use a separate fixture and keep it outside the automated smoke fixture.

From the private runner, obtain an access token through the approved staging Auth0 authorization-code-with-PKCE client using the fictional Staff identity. If a staging web client is already available, verify its login callback and logout manually. The RetailFlow SPA requires `/api/v1` on its own origin, so a staging SPA needs an approved same-origin proxy to the private endpoint. [Frontend API configuration](../frontend/README.md#api-and-server-state)

Keep tokens out of shell history, command arguments and logs. The script prompts for the token as a secure string. It checks the Azure environment, DNS, certificate and liveness, verifies anonymous account reads and order writes return `401`, and verifies the signed-in user can see their store and gets `403` for the other store. It then reserves and confirms one unit of the fictional product and checks committed order events.

```powershell
$apiName = Read-Host 'Private staging API hostname'
$smokeStore = [guid](Read-Host 'Authorized staging store UUID')
$otherStore = [guid](Read-Host 'Existing staging store UUID outside the smoke account scope')
$smokeProduct = [guid](Read-Host 'In-stock staging product UUID')
$submission = [guid]::NewGuid()
$smoke = & ./scripts/test-staging-smoke.ps1 -SubscriptionId $subscription -ApiHostname $apiName `
    -StoreId $smokeStore -OtherStoreId $otherStore -ProductId $smokeProduct -SubmissionId $submission
$smoke
psql $pg -X -W -U '<approved staging observer>' -v ON_ERROR_STOP=1 `
    -v "order_id=$($smoke.OrderId)" -f deploy/azure/staging-smoke.sql
```

Allow up to two minutes as an initial smoke-test budget and rerun only the read-only SQL if processing is still in flight. Require exactly two rows, `order.reserved` and `order.confirmed`, with `published_at`, `audit_processed_at` and `analytics_processed_at` populated and `quarantined_at` null on both. Capture these timestamps and event IDs. The timestamps prove outbox publication and both committed consumer receipts. Check broker health and the Worker logs for acknowledgement and dead-letter anomalies separately. [Messaging recovery and limitations](messaging-reliability.md)

If the API smoke is interrupted, keep the same `$submission`, credentials and body for a deliberate replay. Start a new submission only after reconciling the previous one. The test leaves the confirmed order and its audit trail in staging and consumes one unit. Use the approved fixture restock process when necessary.

## Release checklist and failure handling

- [ ] Record the snapshot or restore point, image digests, migration execution and exact final history, and topology execution. Save UTC times with the release SHA.
- [ ] Record API and Worker revisions, API readiness, authenticated and anonymous status codes, store isolation, and the order ID and outbox and consumer evidence. Store evidence in the restricted release record. Exclude credentials and connection strings.
- [ ] Hold promotion after any target mismatch, failed job, unready replica, authentication or permission failure, missing receipt, or unexpected quarantine. Use the [incident runbook](runbook.md) to diagnose the actual failure. Reuse previous application images only when compatible with the resulting schema. Never restore over the active database or alter migration history to bypass a failure.

## Verification evidence

| Local check | Result |
| --- | --- |
| Bicep 0.50.24 compilation | Foundation, access, workloads, and the staging and demo parameter files compiled offline with synthetic values. |
| `pwsh -NoProfile -File tests/ci/migration-deployment.tests.ps1` | Passed against disposable PostgreSQL 18. Backup restoration, overlapping runner rejection, DDL timeout, all 20 migrations, runtime grants, unchanged repeat and future-history rejection verified. |
| `pwsh -NoProfile -File tests/ci/api-container.tests.ps1 -StagingTls` | Passed. Production container ran as `1654:1654` with PEM TLS on `8080` and `8081`. HTTPS liveness returned `200`, readiness with unavailable PostgreSQL returned `503` and plaintext was refused. The original container smoke test also passed. |
| `pwsh -NoProfile -File tests/ci/worker-container.tests.ps1` | Passed with restricted PostgreSQL and RabbitMQ accounts. SIGTERM cancelled a pending database wait, closed both dependency connections and exited `0` in 0.34 seconds. |
| `dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj -c Release --filter 'FullyQualifiedName~OrderCommitsWhileRabbitMqIsStoppedAndBothConsumersRecover\|FullyQualifiedName~JwtAuthenticationTests\|FullyQualifiedName~HealthAndOpenApiTests'` | 66 passed, zero failed or skipped. Includes JWT validation, probe/authorization checks and PostgreSQL and RabbitMQ outage recovery. |

Hosted acceptance remains pending until the checklist is run against the approved subscription, staging Auth0 tenant, staging RabbitMQ vhost, managed PostgreSQL, and actual Azure probes. The Azure CLI was unavailable locally. No Azure resources were created.
