# Azure resource usage and cost review

Reviewed December 26, 2026 UTC. This workspace has no authenticated Azure CLI session, billing export, or CloudAMQP or Auth0 usage report. The deployed inventory, actual charges, broker plan, idle hours and log volume could not be verified. The configuration below describes the repository. The estimates use public retail rates and explicit workload assumptions. Invoice and telemetry evidence remain required before deciding what to resize or cancel.

## Configured resources and current rates

Microsoft's public Retail Prices API returned the following East US 2 USD consumption meters on the review date. The model uses 730 hours, shows prices before grants, and assumes no credits or contracted discounts. The raw API responses are in `TestResults/cost-review/retail-prices/`. [Azure Retail Prices API](https://learn.microsoft.com/en-us/rest/api/cost-management/retail-prices/azure-retail-prices)

| Component | Repository configuration and usage to verify | Public rate or illustrative cost |
| --- | --- | --- |
| API | Consumption, 0.5 vCPU and 1 GiB. Demo can scale 0–1 and staging remains 1–1. Check replica hours, revision overlap, request counts, cold-start latency and working set. | $0.000024/active vCPU-second, $0.000003/idle vCPU-second and $0.000003/GiB-second. Requests are $0.40 per million before grants. Forty active demo hours with zero replicas otherwise cost **$2.16** in compute. One always-on staging API replica models **$11.83–$39.42** in compute if fully idle or fully active. [Container Apps pricing](https://azure.microsoft.com/en-us/pricing/details/container-apps/) |
| Worker and jobs | Worker 0.25 vCPU and 0.5 GiB, 1–1 replica. It polls PostgreSQL for outbox dispatch and reservation expiry, and consumes RabbitMQ messages. Migration, topology and smoke jobs run on demand. Check active/idle billed usage, polling workload and job duration. | One Worker replica allocates 657,000 vCPU-seconds and 1,314,000 GiB-seconds per 730 hours. At the same app rates the idle and active scenarios cost **$5.91 and $19.71**. Job executions are additional. The published monthly Container Apps grants are 180,000 vCPU-seconds, 360,000 GiB-seconds and 2 million requests per subscription. The Worker alone allocates 3.65× both resource grants. Check actual grant consumption across both environments. [Compute and billing](https://learn.microsoft.com/en-us/azure/container-apps/structure) · [Container Apps pricing](https://azure.microsoft.com/en-us/pricing/details/container-apps/) |
| PostgreSQL | Version 18, Burstable `Standard_B1ms`, 32 GiB provisioned, no HA or geo backup, 14-day PITR, autogrow off. Check CPU credits, connections, storage, backup usage and I/O during order smoke. | The B1MS meter is $0.017/hour and the standard Flexible Server storage meter is $0.115 per provisioned storage unit-month, for **$16.09** at 730 compute hours and 32 billed storage units. The LRS backup meter lists $0.095/GB-month for usage above the included storage-size allowance. Validate the storage/IOPS meters and actual backup usage before relying on the estimate. [PostgreSQL pricing](https://azure.microsoft.com/en-us/pricing/details/postgresql/flexible-server/) · [Backup storage billing](https://learn.microsoft.com/en-us/azure/postgresql/backup-restore/concepts-backup-restore#backup-storage-cost) |
| Static Web Apps | Demo only, Standard, intended to link a separate Azure backend. The link and public API transport still require approval and verification. | **$9/month** for the Standard app. The catalog has a $0.20/GB bandwidth meter after its 100 GB tier, subject to subscription allowance. Free can host a separate public-only preview. It cannot replace Standard for the linked workspace. The proposed gateway, if needed, is additional. [Static Web Apps pricing](https://azure.microsoft.com/en-us/pricing/details/app-service/static/) · [Linked API requirement](https://learn.microsoft.com/en-us/azure/static-web-apps/apis-container-apps) |
| ACR Basic | One per foundation. Inspect `StorageUsed`, locked releases and old staging tags. | $0.1666/day, about **$5.07** per 730 hours. Includes 10 GB of storage with an additional data-storage meter of $0.10/GB-month. Only consider Premium if justified by private access or throughput requirements. [ACR pricing](https://azure.microsoft.com/en-us/pricing/details/container-registry/) |
| Log Analytics | Pay as you go, Container Apps console and system logs plus vault audit events, 30 days retention and 0.2 GB daily ingestion cap. Check billed volume by table and cap events. | Analytics Logs ingestion is **$2.76/GB** above the published 5 GB monthly tier for eligible billing accounts. With six billed GB before grants, list cost is $16.56. If the full 5 GB benefit is available to this workspace after other usage, that example is $2.76. The cap can overshoot and can interrupt security or incident evidence. [Azure Monitor pricing](https://azure.microsoft.com/en-us/pricing/details/monitor/) · [Daily cap behavior](https://learn.microsoft.com/en-us/azure/azure-monitor/logs/daily-cap) |
| Key Vault and private network | Standard vault with one private endpoint and a private DNS zone. PostgreSQL has a separate private DNS zone. Keep the private boundaries. | Standard vault operations list at **$0.03/10,000**. The global standard Private Endpoint meter is $0.01/hour, or **$7.30** at 730 hours. The first applicable data-processing tier lists $0.01/GB in either direction. Price DNS zones and queries, egress, data processing and the private runner against the approved account. [Key Vault pricing](https://azure.microsoft.com/en-us/pricing/details/key-vault/) · [Private Link pricing](https://azure.microsoft.com/en-us/pricing/details/private-link/) · [Azure DNS pricing](https://azure.microsoft.com/en-us/pricing/details/dns/) |
| RabbitMQ | External provider selection remains open. RetailFlow declares quorum source and dead-letter queues and needs publisher confirms and at-least-once dead lettering. Confirm plan support and network controls before contracting. | CloudAMQP lists shared Little Lemur for free and Tough Tiger at **$19/month**. Its dedicated RabbitMQ Sassy Squirrel example is **$50/month** for one node, a Big Bunny three-node example is **$297/month**, and a dedicated VPC add-on is listed at **$99/month**. Verify Azure region, provider billing channel, firewall/private connectivity, data transfer, topology support and availability before using any of those figures. Shared plans do not establish the required queue and isolation behavior. [CloudAMQP RabbitMQ pricing](https://www.cloudamqp.com/plans/) · [Provider plan tradeoffs](https://www.cloudamqp.com/blog/shared-vs-dedicated-plan/) |
| Auth0 | Separate hosted tenant settings and application profiles must preserve the login, management invitation, MFA, machine-client and email requirements. | The public Free plan lists up to 25,000 MAUs. Confirm the required MFA, tenant and Actions features, machine-to-machine quotas and email service cost on the actual tenant before treating it as free. [Auth0 pricing](https://auth0.com/pricing) |

The demo models **$45.53–$59.33/month** for PostgreSQL compute and storage, ACR Basic, Static Web Apps Standard, one private endpoint, 40 active API hours and one continuously allocated Worker. This illustrative subtotal excludes requests, jobs, logging, Key Vault transactions, DNS and network data, extra backup storage, runner, backup archive storage, gateway, external providers and the separate staging stack. Price the final gateway after clearing the [deployment security gate](deployment-security-review.md).

## Collect actual usage before resizing

Use Cost Management Reader at each reviewed resource group and Monitoring Reader for metrics. Check whether the billing owner allows cost views. Select the approved subscription. Run [the read-only snapshot](../scripts/get-azure-cost-evidence.ps1) locally and keep the evidence in restricted operations storage. It captures current resource IDs and tiers, deployed app replica bounds and sizes, PostgreSQL state and backup configuration, and daily actual-cost pages by resource and service. It preserves the response currency. Absent records and denied access are reported separately from costs. Azure's open period can include provisional charges. Compare with the closed invoice and cost items charged outside both groups. [Cost scopes and permissions](https://learn.microsoft.com/en-us/azure/cost-management/understand-work-scopes) · [Cost data coverage](https://learn.microsoft.com/en-us/azure/cost-management-billing/costs/understand-cost-mgt-data)

```powershell
$subscription = [guid](Read-Host 'Approved Azure subscription ID')
$group = 'rg-retailflow-demo'
$evidence = "TestResults/cost-review/$(Get-Date -Format yyyyMMdd-HHmmss)-$group"
New-Item -ItemType Directory -Force $evidence | Out-Null
./scripts/get-azure-cost-evidence.ps1 -SubscriptionId $subscription -ResourceGroup $group `
    -Period TheLastMonth | Set-Content "$evidence/last-month.json"
./scripts/get-azure-cost-evidence.ps1 -SubscriptionId $subscription -ResourceGroup $group `
    -Period MonthToDate | Set-Content "$evidence/month-to-date.json"
```

Repeat for `rg-retailflow-staging` if it is active. Match UTC windows across cost and usage evidence. Record observed p95 and peak demand, reservation expiry delay, outbox age, and the result of an order and sign-in smoke before and after any approved change.

1. In Azure Monitor Metrics, inspect the API and Worker's `Replicas`, `UsageNanoCores`, `WorkingSetBytes`, `RxBytes` and `Requests` by revision or replica. Include a quiet period and a representative demo session. Use actual Cost Management meters to distinguish active from idle billing. The Worker can bill as active when CPU or traffic crosses Azure's threshold even if there are no browser requests. Inspect job execution history separately. [Container Apps metrics](https://learn.microsoft.com/en-us/azure/container-apps/metrics) · [Active and idle rates](https://azure.microsoft.com/en-us/pricing/details/container-apps/)
2. Review PostgreSQL remaining CPU credits, CPU, `active_connections`, `storage_used`, `backup_storage_used`, I/O and readiness. Check that the server runs only for the intended service window. Verify current storage and the restore window before approving a stop or any tier adjustment. [PostgreSQL metrics](https://learn.microsoft.com/en-us/azure/azure-monitor/reference/supported-metrics/microsoft-dbforpostgresql-flexibleservers-metrics)
3. In each Log Analytics workspace, use the aggregate query below. Compare it with **Usage and estimated costs**, check quota warnings and correlate the largest tables with the actual ingestion meter. Check workspace-wide billed volume before attributing a shared workspace to RetailFlow. [Log Analytics usage queries](https://learn.microsoft.com/en-us/azure/azure-monitor/logs/analyze-usage)

   ```kusto
   Usage
   | where TimeGenerated >= ago(8d) and StartTime >= startofday(ago(7d)) and EndTime <= startofday(now())
   | where IsBillable == true
   | summarize BilledQuantity = sum(Quantity) by Day = bin(StartTime, 1d), DataType, Plan, QuantityUnit
   | order by Day desc, BilledQuantity desc
   ```

4. Capture the actual CloudAMQP invoice or Marketplace charge along with plan, add-ons, region, bytes transferred, current connections, queue depth, unacknowledged and dead-letter counts. Compare it with candidate plans using the protected staging topology smoke. Capture Auth0 billing, MAUs, machine-to-machine volume and email service charges separately. Remove duplicate entries when a provider is already billed through Azure Marketplace. Count off-group expenses such as registry, recovery resources, DNS zones, private runners, NAT or firewall, public IPs and a gateway exactly once.

## Reduce cost without breaking the demo

| Priority | Change to evaluate | Acceptance condition |
| --- | --- | --- |
| 1 | Keep the demo API minimum at zero. Raise it temporarily only for a scheduled demo if measured cold starts are disruptive, then return it to zero. Keep the Worker at one replica when accepting orders. Avoid a RabbitMQ-only scale trigger because expiry and outbox work starts in PostgreSQL. | Rehearse sign-in, deep links, pagination after an idle period, order reservation, expiry and confirmed-order receipts. Confirm the lower allocation meets the observed latency and backlog requirements. |
| 2 | Retain `B1ms` and the existing storage/backup policy while tests show headroom. Before hosting, keep unused private runners and recovery servers down or clean them up. Consider scheduled database downtime for unused staging only. Stop intake, wait for outbox and scheduled work to drain, stop stage writers, then stop the database in an approved maintenance window. | Re-start dependencies and the Worker, wait for readiness and run staging smoke before returning traffic. PostgreSQL resumes automatically after seven days and still incurs storage and backup charges while stopped. Keep the public demo database available while serving signed-in traffic. [Flexible Server stop behavior](https://learn.microsoft.com/en-us/azure/postgresql/configure-maintain/how-to-stop-server) |
| 3 | Price the lowest RabbitMQ plan that passes the actual queue, recovery and approved network checks. Compare a dedicated vhost on a separately approved existing provider account only if staging/demo access and failure boundaries can be preserved. Delay a paid broker and linked gateway while the authenticated demo is gated. | Verify topology declaration, AMQPS and scoped accounts, outbox publishers and both consumer receipts, redelivery and bounded backlog. Assess billing and failure impact before any broker move. |
| 4 | Reduce duplicate diagnostic routes and repetitive operational messages after measuring their share. Keep vault audit, actionable errors and the existing retention while tuning volume. Keep Redis and optional telemetry collectors out of the baseline until there is a measured need. Tighten storage lifecycle for disposable artifacts only. | Confirm alert delivery, explainable order traces and vault audit retention. Preserve the active and previous rollback digests and records under incident hold. [Registry retention](container-registry.md#retention-and-audit) |

## Managed budget alerts

[The budget template](../deploy/azure/budget.bicep) adds one monthly `Cost` budget to the approved demo or staging resource group. It emails the specified owner at **50%, 80% and 100% actual** and **100% forecast**. The amount uses the subscription's billing currency and must be chosen from the approved scoped estimate. Azure Cost Management Contributor at the chosen scope can manage the budget. Use the deployment operator with matching deployment permissions when applying the template. Group-scoped alerts do not cover separately billed providers or off-group Azure costs. Configure separate provider notifications and any wider subscription report with FinOps.

At 50%, check how fast the environment is using the budget. At 80%, investigate the top meter and postpone optional spend. At a forecast or actual 100%, notify the owner and finance, pause new resource provisioning and review the safe reductions above. Confirm delivery to the approved alias when Azure next evaluates a reached threshold. Budget alerts do not stop resources. Azure typically reports cost data after 8–24 hours and evaluates budgets daily, so notifications are unsuitable as a hard spending cap. [Azure budgets and thresholds](https://learn.microsoft.com/en-us/azure/cost-management-billing/costs/tutorial-acm-create-budgets)

Build the resource only after the amount, billing currency, recipient, group and expiration are reviewed. The preview uses an owner-provided alias kept out of source and the command line. Use the first day of the current UTC month as the start. The example expires after one year.

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$subscription = [guid](Read-Host 'Approved Azure subscription ID')
$group = 'rg-retailflow-demo'
$today = [DateTime]::UtcNow.Date
$start = $today.AddDays(1 - $today.Day)
$parameters = New-TemporaryFile
try {
    @{
        '$schema' = 'https://schema.management.azure.com/schemas/2019-04-01/deploymentParameters.json#'
        contentVersion = '1.0.0.0'
        parameters = @{
            monthlyAmount = @{ value = [int](Read-Host 'Approved amount in billing currency') }
            notificationEmail = @{ value = Read-Host 'Approved budget alert email alias' }
            startDate = @{ value = $start.ToString('yyyy-MM-ddT00:00:00Z') }
            endDate = @{ value = $start.AddYears(1).ToString('yyyy-MM-ddT00:00:00Z') }
        }
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $parameters.FullName
    $target = @('--subscription', $subscription, '--resource-group', $group, '--template-file', 'deploy/azure/budget.bicep',
        '--parameters', "@$($parameters.FullName)")
    az deployment group what-if @target --result-format ResourceIdOnly
    if ((Read-Host 'After approval, type APPLY to create or update this single budget') -ceq 'APPLY') {
        az deployment group create @target --name retailflow-budget --output none
        $budgetId = "/subscriptions/$subscription/resourceGroups/$group/providers/Microsoft.Consumption/budgets/retailflow-monthly-cost"
        az rest --method get --url "https://management.azure.com${budgetId}?api-version=2024-08-01" `
            --query '{amount:properties.amount,timeGrain:properties.timeGrain,timePeriod:properties.timePeriod,alerts:keys(properties.notifications)}' -o json
    }
} finally {
    Remove-Item -LiteralPath $parameters.FullName -Force
}
```

## Decommission a demo environment

These steps require an approved retirement record. Use the exact subscription and demo group ID. For staging retirement use a separate ticket and adjust the target only after dependent deployment jobs and environment shares have been reviewed.

1. Inventory the group, locks, external providers and resources outside the group. Confirm whether the registry, subscription budget, runner, DNS zones, backup vault, broker vhost, Auth0 tenant or GitHub identity are shared. Mark each as retain, detach or remove. Preserve the inventory and final cost snapshot before deletion.
2. Freeze demo releases and stop new writes. Drain in-flight orders and outbox processing, record any remaining work, and stop demo workers after reconciliation. Capture an approved backup and verify a restore on a separate target. Preserve required backups, retained image digests, deployment configuration, and authorized audit evidence outside the group. Managed PITR alone is insufficient evidence of retention after deleting the source. Allow an approved window for any recovery resource. [Azure recovery procedure](azure-postgresql-recovery.md) · [Application rollback evidence](application-rollback.md)
3. Detach the demo site's linked backend and any dedicated domains. Revoke the demo's publication credential, federated grants, Auth0 clients and vault access under the relevant operator identities. Remove only the demo account or vhost on a shared RabbitMQ service after reviewing its dependencies. Cancel a dedicated broker plan in the correct provider billing portal or Marketplace channel and retain cancellation evidence. Preserve other tenants, registry consumers and resource-group dependencies.
4. Review the explicit target and check that the group contains only approved resources. Remove any blocking lock only with the operator who owns it. Delete the approved dedicated group through Azure Portal or use the confirmed command below. Keep Key Vault soft-delete and purge protection intact. Never delete a shared group to remove one service. [Azure resource-group deletion](https://learn.microsoft.com/en-us/azure/azure-resource-manager/management/delete-resource-group)

   ```powershell
   $ErrorActionPreference = 'Stop'
   $PSNativeCommandUseErrorActionPreference = $true
   $subscription = [guid](Read-Host 'Approved Azure subscription ID')
   $group = 'rg-retailflow-demo'
   $expected = "/subscriptions/$subscription/resourceGroups/$group"
   $actual = az group show --subscription $subscription --name $group --query id -o tsv
   if ($actual -ne $expected) { throw 'Resource group does not match the approved demo target.' }
   az resource list --subscription $subscription --resource-group $group --query '[].{name:name,type:type,location:location}' -o table
   az lock list --subscription $subscription --resource-group $group -o table
   if ((Read-Host 'After reviewing the inventory, type the exact approved resource group ID to delete') -ceq $expected) {
       az group delete --subscription $subscription --name $group
       az group exists --subscription $subscription --name $group
   }
   ```

5. Record `az group exists` returning `false`, provider cancellations, and any approved retained resource and expiry date. Verify no temporary restore hosts, runner disks, dedicated public IP or NAT, logs workspace, DNS zones, registry storage or backup archive remain billable without an owner. Check both current Cost Management and the next closed invoice after ingestion catches up. Historical charges can remain visible after deletion. Keep the separate subscription oversight alert until final spend is reconciled.

## Verification

- Recalculated the scenario from the saved public price rows. It reproduced the USD $45.53–$59.33 subtotal with no grant offsets assumed.
- `pwsh -NoProfile -File tests/ci/cost-review.tests.ps1` passed simulated Azure cost and inventory queries, including pagination, absent data, billing denial and refusal of invalid scopes and continuation URLs.
- `pwsh -NoProfile -File tests/ci/cloud-security.tests.ps1 -Bicep <verified-bicep-path>` passed with Bicep 0.50.24. The emitted template contains one conditional resource-group budget and four email-only alerts using the approved recipient parameter.

Actual spend, alert delivery and live cleanup remain unverified. No budget was activated and no cloud resource was changed or removed.
