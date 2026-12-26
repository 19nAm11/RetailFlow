# RetailFlow Azure deployment plan

Start with a single-region, fictional-data demo. Use Azure Container Apps Consumption for the API and Worker, Azure Database for PostgreSQL Flexible Server, managed RabbitMQ, and Azure Static Web Apps Standard. Keep the SPA and `/api/v1` on one public origin. Resource creation, provider trials, paid upgrades, and cleanup require separate approval. The commands below are proposed deployment steps.

The [Bicep deployment guide](../deploy/azure/README.md) provides the repeatable infrastructure path. Use its staged commands instead of creating the same resources twice with the manual examples in this plan.

```mermaid
flowchart LR
    Browser -->|HTTPS| SWA[Static Web Apps Standard]
    Browser <-->|OIDC PKCE| Auth0[Auth0 demo tenant]
    SWA -->|Linked /api routes| API[Container Apps API]
    API -->|TLS| PG[(Private PostgreSQL)]
    Worker[Container Apps Worker] -->|TLS| PG
    Worker <-->|AMQPS| Broker[Managed RabbitMQ]
    API -->|HTTPS discovery and JWKS| Auth0
    Jobs[Manual migration and topology jobs] --> PG
    Jobs --> Broker
```

## Resources and cost controls

| Resource | Initial demo choice | Main cost and scaling considerations |
| --- | --- | --- |
| Container Apps | One VNet-integrated workload-profiles environment using its Consumption profile. API `0.5 vCPU / 1 GiB`, `0–1` replicas. Worker `0.25 vCPU / 0.5 GiB`, `1–1` replicas, no ingress. Use single-revision mode initially. | API scale-to-zero introduces cold starts. Set API minimum to 1 for a scheduled demonstration if cold starts are disruptive. The Worker polls PostgreSQL for expiry and outbox work even when RabbitMQ is empty. Its continuous replica incurs compute and memory usage. Budget for active as well as idle billing. [Container Apps pricing](https://azure.microsoft.com/en-us/pricing/details/container-apps/) · [Scaling rules](https://learn.microsoft.com/en-us/azure/container-apps/scale-app) |
| PostgreSQL Flexible Server | Smallest available Burstable SKU that passes the demo workload, single zone, no HA initially. Use the smallest viable storage allocation and 14-day backup retention. | A running server is a recurring baseline even when the API scales down. Storage, IOPS, excess backup storage, and HA add cost. Use built-in recovery to a separate server. Managed server stop/start can reduce scheduled compute usage and interrupts Worker processing. [PostgreSQL pricing](https://azure.microsoft.com/en-us/pricing/details/postgresql/flexible-server/) · [RetailFlow backup policy](postgresql-backups.md) |
| RabbitMQ | Evaluate CloudAMQP's **RabbitMQ** plans, beginning with the lowest managed plan that passes the compatibility checks below. Prefer an Azure region near the Worker where the provider offers it. | Shared plans have lower fixed cost and quotas. Dedicated capacity, private networking, cross-region transfer, and higher durability requirements can dominate this demo bill. A small private VM is a fallback only if an owner accepts patching, disk, backup and recovery duties. [CloudAMQP plans](https://www.cloudamqp.com/plans.html) |
| Static Web Apps | Standard with the API linked as an existing Container Apps backend. | Standard has a recurring charge and possible bandwidth overages. Free can host the public-only showcase or an early static preview. Linking a Container App requires Standard. A separate same-origin edge gateway adds another paid service if linked ingress cannot satisfy the auth or routing checks. [Static Web Apps pricing](https://azure.microsoft.com/en-us/pricing/details/app-service/static/) · [Link a Container Apps API](https://learn.microsoft.com/en-us/azure/static-web-apps/apis-container-apps) |
| Registry, secrets and logs | ACR Basic with admin credentials disabled, Key Vault Standard, managed identities, Azure Monitor diagnostic settings with short supported retention. | Registry storage and image retention, Key Vault requests, and log ingestion can add steady cost. Keep deployment digests needed for rollback. Retain sanitized structured logs, sample traces, and review ingestion before adding collectors. [ACR pricing](https://azure.microsoft.com/en-us/pricing/details/container-registry/) · [Azure Monitor pricing](https://azure.microsoft.com/en-us/pricing/details/monitor/) |

Use the [resource usage and cost review](azure-cost-review.md) to compare current rates with real billing and utilization, price external providers and private networking, and configure the per-environment budget alert. Leave Redis, dedicated compute, HA and cross-region replication out of the initial budget unless separately approved.

## Network and release prerequisites

- Put the Container Apps environment in a dedicated `/26` subnet delegated to `Microsoft.App/environments`. Use a separate `/28` subnet delegated to `Microsoft.DBforPostgreSQL/flexibleServers`. Link the PostgreSQL private DNS zone to the same VNet. Connect by the server FQDN with Npgsql `SSL Mode=VerifyFull` and the current Azure certificate chain. Leave PostgreSQL off public ingress. Keep the Worker and initialization jobs without ingress. [Container Apps networking](https://learn.microsoft.com/en-us/azure/container-apps/custom-virtual-networks) · [PostgreSQL private networking](https://learn.microsoft.com/en-us/azure/postgresql/flexible-server/concepts-networking-private)
- Allow API egress to Auth0 discovery and JWKS via HTTPS and both runtimes' required Azure platform endpoints. Allow the Worker and topology job to reach the provider's AMQPS endpoint, typically TCP 5671, with certificate and hostname verification. Do not use broker management credentials at runtime. If the provider requires IP allowlisting, price a supported static egress option such as NAT Gateway before approval. If private broker transport is required, confirm the exact provider plan and region support a private connection to the Azure VNet. [Container Apps NAT integration](https://learn.microsoft.com/en-us/azure/container-apps/custom-virtual-networks#azure-nat-gateway-integration) · [Broker permissions](infrastructure-access.md#rabbitmq)
- Obtain provider confirmation and run RetailFlow's `declare-topology` using the intended RabbitMQ engine and plan. The topology needs quorum source and dead-letter queues, at-least-once dead lettering, `reject-publish` overflow, publisher confirms, and separate topology and Worker identities. Verify actual queue arguments, binds and a rejected delivery. A successful AMQP connection alone proves none of those capabilities. Select a dedicated RabbitMQ plan or defer the hosted demo if a shared plan cannot meet the contract. [RabbitMQ quorum queues](https://www.rabbitmq.com/docs/quorum-queues) · [RetailFlow topology](../src/RetailFlow.Infrastructure/Messaging/RabbitMqTopology.cs)
- Azure lists PostgreSQL 19 as preview in its supported-version guide. Use the newest generally available major offered in the chosen region, with PostgreSQL 18 as the first candidate. Run the full migrations, role scripts, concurrency checks, and backup/restore with that major before first deployment. Start from a clean schema with an approved fictional fixture. A PostgreSQL 19 local dump is outside this compatibility plan for a PostgreSQL 18 target. Also verify the managed administrator can provision ownership and restricted roles under Azure's privilege model. [Flexible Server versions](https://learn.microsoft.com/en-us/azure/postgresql/flexible-server/concepts-supported-versions) · [RetailFlow migrations](ef-core.md)

### API ingress and health gates

Container Apps HTTP ingress terminates TLS and replaces `X-Forwarded-Proto`. The demo accepts one exact `https` value on port 8080 only from explicit proxy peers after linking. Keep **Allow insecure connections** off. Forwarded hosts and client addresses are ignored, so limits keyed by socket address can be shared across clients. Verify that behavior before launch. [Container Apps HTTP ingress](https://learn.microsoft.com/en-us/azure/container-apps/ingress-overview) · [ASP.NET Core proxy configuration](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/proxy-load-balancer?view=aspnetcore-10.0) · [RetailFlow API transport](api-container.md#runtime-configuration)

The hosted profile restricts HTTPS port `8081` to health routes and keeps the demo health aliases off port `8080`. Keep that listener unexposed by ingress and preserve the readiness peer allowlist. Service ingress uses `8080`. Startup and liveness use `/health/live`, and readiness uses `/health/ready`. Verify the platform probe uses the intended listener and that the public proxy cannot serve readiness. A PostgreSQL outage should fail readiness while liveness stays up. The Worker has no HTTP ingress or HTTP health endpoint. Monitor its replica state, outbox age and subscriptions. Rehearse the platform's shutdown behavior with the Worker's SIGTERM drain. [Container Apps probes](https://learn.microsoft.com/en-us/azure/container-apps/health-probes) · [RetailFlow probe semantics](local-health.md#deploy-the-probes)

Use the [phased demo link](../deploy/azure/README.md#3-bring-up-the-verified-runtime-contract-and-release-the-frontend) after private probes pass. Keep forwarding disabled until the link and platform policy have been verified. Verify the linked ingress layer forwards the browser's Auth0 bearer credential to RetailFlow, preserves Problem Details and `X-Correlation-ID`, and denies direct public calls to the Container Apps origin. Keep RetailFlow's store authorizations server-side. If the link interferes with the token or route contract, stop before launch and review a same-origin gateway that can meet those requirements. The SPA's `VITE_API_BASE_URL` only accepts a relative same-origin path. [Linked backend behavior](https://learn.microsoft.com/en-us/azure/static-web-apps/apis-container-apps) · [Browser configuration](../frontend/src/shared/config/environment.ts)

## Provisioning sequence after approval

### 1. Subscription, region and network

In the Azure portal, select the approved subscription and create a demo-only resource group. Pick a common available region for PostgreSQL and Container Apps and a supported Static Web Apps region. Select address ranges that do not overlap existing networks. The CLI example below uses `eastus2` and private example ranges. Replace these choices where needed. Use Azure CLI with the Container Apps extension and register required resource providers only in the approved subscription. [Container Apps CLI](https://learn.microsoft.com/en-us/cli/azure/containerapp/env)

```powershell
az login
az account set --subscription '<approved subscription ID>'
az account show --query '{name:name,id:id,tenant:tenantId}' -o table
az extension add --name containerapp --upgrade
$rg = 'rg-retailflow-demo'
$region = 'eastus2'
$vnet = 'vnet-retailflow-demo'
$aca = 'cae-retailflow-demo'
az group create -n $rg -l $region
az network vnet create -g $rg -n $vnet -l $region --address-prefixes 10.84.0.0/23
az network vnet subnet create -g $rg --vnet-name $vnet -n apps --address-prefixes 10.84.0.0/26 --delegations Microsoft.App/environments
az network vnet subnet create -g $rg --vnet-name $vnet -n postgres --address-prefixes 10.84.0.64/28 --delegations Microsoft.DBforPostgreSQL/flexibleServers
az network vnet subnet create -g $rg --vnet-name $vnet -n private-endpoints --address-prefixes 10.84.0.80/28
$appSubnet = az network vnet subnet show -g $rg --vnet-name $vnet -n apps --query id -o tsv
az containerapp env create -g $rg -n $aca -l $region --enable-workload-profiles true `
  --infrastructure-subnet-resource-id $appSubnet --logs-destination azure-monitor
```

In **Container Apps Environment → Diagnostic settings**, send only needed system and console logs to an approved workspace. Set retention and alert on ingestion. Avoid recording request bodies or tokens. [Observability and privacy](operational-logging.md)

### 2. Provision dependencies and credentials

1. In **Azure Database for PostgreSQL Flexible Server → Create**, choose the tested major and the approved Burstable SKU. In **Networking**, choose private access with VNet integration, select the `postgres` subnet, and create or select the linked private DNS zone. In **Backup**, set 14 days. Create the `retailflow` database and verify the FQDN resolves inside the app VNet. [Azure Portal PostgreSQL quickstart](https://learn.microsoft.com/en-us/azure/postgresql/flexible-server/quickstart-create-server-portal)
2. In the broker provider's console, choose the approved RabbitMQ plan, create the environment vhost, and provision separate topology and runtime credentials. Apply `config/rabbitmq/permissions.json` to the runtime user. Do not share the local development vhost, accounts, or data. [RabbitMQ accounts](infrastructure-access.md#rabbitmq)
3. Use the [foundation template](../deploy/azure/README.md) to provision the runtime Key Vault with Azure RBAC, a private endpoint and private DNS, and public access and trusted-service bypass disabled. Seed it from the private operator runner and use one identity per workload with its own secret-scoped read grants. Verify the live controls in the [deployment security review](deployment-security-review.md#hosted-verification). [Container Apps Key Vault references](https://learn.microsoft.com/en-us/azure/container-apps/manage-secrets)

### 3. Publish release images to the authenticated registry

Create **Container Registry → Basic** and leave the admin account disabled. Use the registry's RBAC mode with `AcrPull` for the approved runtime and job identities. For an ABAC-enabled registry, grant the equivalent repository-reader role and scope. Use a separate publishing identity with push access. Permit ARM audience tokens for the managed registry pull flow when required. For CI, use GitHub OIDC workload identity federation and an approved deployment environment. [Managed registry pull](https://learn.microsoft.com/en-us/azure/container-apps/managed-identity-image-pull)

Use the [immutable registry workflow](container-registry.md) to build, scan, and publish the API and Worker. Deploy both verified `registry/repository@sha256:…` references from one publication receipt. Keep the previously verified digests for rollback. [Image policy](dependency-security.md)

### 4. Run initialization jobs before admitting traffic

In **Container Apps Jobs → Create**, create manual single-execution jobs on the same environment, with no ingress, separate identities, a bounded timeout and zero automatic retries on failure. Use a reviewed migration image or a private runner on the VNet for the initial PostgreSQL role provisioning, EF migration script, and runtime grants. The API image does not carry the EF tooling. Run migrations as the migrator and keep operator credentials away from the runtimes. Use the Worker image with argument `declare-topology` and the topology AMQPS secret for the other job. Confirm both executions complete successfully and capture their sanitized output before deploying the API and Worker. [Manual jobs](https://learn.microsoft.com/en-us/azure/container-apps/jobs)

```powershell
az containerapp job start -g $rg -n retailflow-migrate
az containerapp job execution list -g $rg -n retailflow-migrate -o table
az containerapp job start -g $rg -n retailflow-topology
az containerapp job execution list -g $rg -n retailflow-topology -o table
```

Wait for each execution's successful status and verify applied migration IDs, restricted grants and queue bindings. Create hosted demonstration records through the approved setup flow using Auth0 subjects and explicit store grants. Keep the local seed and bootstrap identities confined to local development.

### 5. Deploy and configure API and Worker

Use the [versioned secret bindings and phased workload deployment](../deploy/azure/README.md#3-bring-up-the-verified-runtime-contract-and-release-the-frontend) with the same foundation and group. Review the plan for immutable images, hosted profile, secret volumes, private HTTPS probes and a Worker without ingress. A standalone `az containerapp create` with only database and identity settings omits required probe and authentication controls.

Inspect runtime state and Worker `TopologyVerified`, `ConsumerStarted` and outbox signals. Use a protected persistent Data Protection key ring before requiring pagination cursors to survive scale-to-zero or multiple API replicas. Validate deployment transitions and do not rely on the one-replica target to prevent all overlap during revision replacement. [API runtime configuration](api-container.md#runtime-configuration) · [Worker observability](messaging-observability.md)

### 6. Deploy and link the static frontend

After approval, provision the Standard site and complete the [API ingress and health gates](#api-ingress-and-health-gates). Follow the [frontend deployment runbook](frontend-deployment.md) to link the existing API, register the exact Auth0 redirects, build and scan the artifact, publish it, and verify the hosted session behavior. Enable hosted invitation and privileged access only after their provider flows are configured and tested.

## Acceptance and cleanup

- Verify private database DNS and TLS, applied migrations, runtime grant denials, both Worker subscriptions, and outbox drain. Use repository health tests and fault checks as a baseline, then record a hosted rehearsal. Verify same-origin browser sign-in, logout, store isolation, unauthenticated `401`, authenticated scope denial, deep links and the 404 behavior. Exercise one fictional reservation and confirmation and reconcile its inventory and analytics. Verify PostgreSQL outage affects readiness without forcing liveness restarts. Check alerts and restore to a different server before declaring recovery verified. [Operational readiness evidence](operational-readiness.md) · [Incident runbook](runbook.md)
- For rollback, record previous image digests and config revisions. Restore a known-good revision or redeploy approved images only if the current schema is compatible. For destructive migrations or incompatible schema changes, stop writes and follow the isolated [Azure PostgreSQL recovery procedure](azure-postgresql-recovery.md).
- For approved teardown, follow the [decommissioning procedure](azure-cost-review.md#decommission-a-demo-environment) to drain workloads, retain recovery evidence, verify the deletion scope and reconcile external charges.

This plan was reviewed against repository configuration and provider documentation. Azure resources were not created, and no hosted pricing quote, deploy, or live transport and authorization acceptance run was performed.
