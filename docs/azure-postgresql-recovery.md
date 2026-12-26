# Azure PostgreSQL backup and recovery

RetailFlow staging and demo use Azure Database for PostgreSQL Flexible Server. The [foundation template](../deploy/azure/foundation.bicep) declares PostgreSQL 18, Burstable `Standard_B1ms`, 32 GiB of storage, 14-day backup retention, private VNet integration and geo-redundant backups disabled. Verify the actual settings after provisioning. The same-region recovery plan can restore from an operator error or data corruption within the available window. A regional outage requires a separately designed recovery path.

## Retention, cost and access

| Option | RetailFlow policy |
| --- | --- |
| Automated backups and point-in-time recovery (PITR) | Azure takes scheduled server snapshots and archives WAL. Retention can range from 7 to 35 days. Keep the configured 14 days. Before a schema change, record a UTC point after the last known-good change and verify it is in the restore window. If that point cannot be verified or must outlive PITR, take a logical backup and verify its recovery before proceeding. |
| On-demand backups | The selected Burstable tier does not support them. On eligible tiers, on-demand snapshots share the server's backup retention window. Use the automated restore point or a verified logical backup for pre-change protection on this tier. |
| Longer retention or independent recovery | Keep approved pre-change logical dumps for 30 days, or longer when required by an incident hold. Use encrypted, access-controlled storage outside the source resource group and ensure its keys remain recoverable. Record SHA-256, PostgreSQL versions, release and capture times in restricted storage. Evaluate a separately billed Azure Backup vault for longer retention only after verifying SKU, storage, restore mode and access requirements. |
| Region loss | Geo-redundancy must be chosen when creating an eligible server. It is disabled in this deployment. Standard PITR stays in the source region. Geo-restore uses the paired region and the available replicated backup, with a separate data-loss window. Keep an approved independently stored logical copy if recovery must survive loss of the source environment. |

Microsoft manages encryption at rest for platform backups. A customer-managed key, if adopted separately, must remain available during recovery. Restrict changes to retention and backup deletion to designated operators. Confirm that an independent backup has been restored successfully before planned source teardown. [Azure backup and restore options](https://learn.microsoft.com/en-us/azure/postgresql/backup-restore/concepts-backup-restore)

Azure includes backup storage up to the provisioned database storage size (32 GiB at the default setting). Excess snapshot and WAL usage is billed per GB-month. Longer retention, database changes that generate more WAL, and geo-redundancy increase usage. Monitor **Backup Storage Used** (`backup_storage_used`, in bytes) and review regional pricing and Cost Management. A restored server adds its own compute while running and storage and backup charges while retained. Budget for the temporary private runner and any extra network, archive or vault costs. Stopping a server stops new backups and leaves storage charges. [Backup pricing](https://azure.microsoft.com/en-us/pricing/details/postgresql/flexible-server/) · [Azure Monitor metrics](https://learn.microsoft.com/en-us/azure/azure-monitor/reference/supported-metrics/microsoft-dbforpostgresql-flexibleservers-metrics)

- A backup observer needs scoped Azure read access to the source server, backup inventory and metrics. `Microsoft.DBforPostgreSQL/flexibleServers/read` and `Microsoft.DBforPostgreSQL/flexibleServers/backups/read` cover server and backup metadata. The restore operator needs source read access and `Microsoft.DBforPostgreSQL/flexibleServers/write` scoped to the approved recovery resource group. An existing private recovery network also requires `Microsoft.Network/virtualNetworks/subnets/join/action` on its delegated subnet and `Microsoft.Network/privateDnsZones/join/action` on its DNS zone. Grant read access to the network resources the operator must select. Let the network owner create or link those resources separately. Audit the operation in Azure Activity Log. [Azure database permissions](https://learn.microsoft.com/en-us/azure/role-based-access-control/permissions/databases) · [Private network permissions](https://learn.microsoft.com/en-us/azure/postgresql/network/concepts-networking-private#required-rbac-permissions)
- Azure control-plane roles are separate from PostgreSQL logins. Use a dedicated verification login on the restored server with database `CONNECT`, schema `USAGE` and `SELECT` on the tables read by the SQL checks. Use the approved operator for recovery role changes, with credentials available from the protected secret store. API, Worker and normal deployment identities need no backup or restore permissions. Give any logical dump job a reviewable read-only SQL login with enough privileges to include all required tables, sequences and data. [RetailFlow infrastructure access](infrastructure-access.md) · [Logical backup commands](postgresql-backups.md#development-logical-dump)

## Restore limitations

PITR creates a new server and FQDN, with the same PostgreSQL major, in the source subscription and region. It restores the entire server. For RetailFlow's private access profile, choose a private VNet in that region with a delegated subnet and linked private DNS. A separate VNet is preferred for the drill to isolate the original workloads. Native PITR cannot switch a server from private to public access, target another subscription directly, restore into an existing server, or restore just one database. The managed backup files cannot be downloaded or loaded on another PostgreSQL host. Use a verified `pg_dump`/`pg_restore` flow for portability, subject to data residency and access approval. Use a client at least as new as the source, and a target with the same or a separately verified newer major, required extensions, locales and role settings. A local PostgreSQL 19 dump is not approved for restoring into Azure PostgreSQL 18. [Azure custom restore](https://learn.microsoft.com/en-us/azure/postgresql/backup-restore/how-to-restore-custom-restore-point) · [Azure service limits](https://learn.microsoft.com/en-us/azure/postgresql/configure-maintain/concepts-limits#server-restoration) · [PostgreSQL dump compatibility](https://www.postgresql.org/docs/18/app-pgdump.html)

A recovered database can contain older app-user grants, orders, outbox flags and consumer receipts than the live system. Azure PITR does not restore RabbitMQ, Auth0, Key Vault or the app deployment. Compare the recovered schema with candidate app images before connecting any workload. Freeze intake and writers before an incident cutover. Reconcile revoked store access, orders, inventory and RabbitMQ deliveries after the selected point. Keep the Worker off until event IDs, receipts and messages have been reconciled under the [event recovery procedure](event-recovery.md). [Application image rollback](application-rollback.md)

## Managed staging restore drill

1. Use only an approved staging source with fictional data. Preapprove the recovery resource group, budget, private VNet, delegated subnet, DNS zone, private verification runner and expiry time. Confirm they are distinct from the active deployment and that the recovery VNet has no route from the active workloads. Record the source resource ID. Check the 14-day policy, oldest available restore time and recent backup list. Repeat the backup and window check daily and before migrations. A backup inventory entry or rising backup storage metric alone does not establish recoverability.

   ```powershell
   $subscription = Read-Host 'Approved staging subscription ID'
   $sourceGroup = 'rg-retailflow-staging'
   $source = Read-Host 'Approved staging PostgreSQL server name'
   az postgres flexible-server show --subscription $subscription -g $sourceGroup -n $source `
       --query '{id:id, location:location, version:version, state:state, backup:backup, network:network}' -o json
   az postgres flexible-server backup list --subscription $subscription -g $sourceGroup -n $source -o table
   ```

   [Azure backup inventory](https://learn.microsoft.com/en-us/azure/postgresql/backup-restore/how-to-list-all-backups)

2. Use an approved fixture operation to commit one identifiable order before the chosen UTC time and a second after it. Save the two fixture IDs and timestamps in the restricted record. Capture the first order's expected status, line-price snapshots, inventory balance, movements and messaging evidence. Run the baseline SQL below during the window between the two writes if an exact whole-fixture comparison is needed. Keep other writers paused during that window. Allow WAL to archive and confirm the selected point is available in Azure's restore wizard.
3. In Azure Portal, open the approved source server and choose **Restore → Custom restore point**. Select the reviewed UTC time, the approved recovery resource group in the same subscription and region, and a new unique server name such as `rf-staging-restore-<date>-<suffix>`. Set **Private access (VNet Integration)** and the approved recovery subnet and linked DNS zone. Review the plan for a new server with public access disabled before submitting. Keep all RetailFlow connection settings unchanged. Record the request UTC, Azure operation ID, when the server is ready, its resource ID, and its private FQDN. If the restore fails, preserve the error and original server while investigating. [Azure custom restore workflow](https://learn.microsoft.com/en-us/azure/postgresql/backup-restore/how-to-restore-custom-restore-point)
4. From the approved runner, verify that the new FQDN resolves privately and matches the restored server resource ID and TLS certificate. Use a protected libpq service named `retailflow-restore-verify` with that exact host, `dbname=retailflow`, `sslmode=verify-full` and the verification login. Store credentials in a protected password file or approved secret store. Confirm that the service resolves to the **new** server before running the read-only query. Keep results in restricted operations storage.

   ```powershell
   psql 'service=retailflow-restore-verify' -X -qAtw -v ON_ERROR_STOP=1 `
       -f scripts/postgres-restore-check.sql
   ```

5. Verify the pre-point order is present and the post-point order is absent. Compare the retrieved migration IDs, four validated inventory constraints, counts and historical totals with the backup-point baseline. Require zero inventory, reservation, movement and order-total violations. Inspect pending reservation quantities and representative outbox rows and consumer receipts. Separately verify database parameters and extensions, SQL grants and authentication, and denied public connectivity. Use the read-only SQL checks before starting any optional isolated API and verifying readiness, a scoped read and a cross-store denial. Do not attach the rehearsal to the live broker.
6. Record the requested point, the interval bounded by the recovered and missing commits, provisioning and verification durations, findings and any discrepancy. These measurements describe this drill. Keep cutover separate and explicitly approved. After evidence is retained and cleanup is authorized, confirm the restore resource ID and remove only the temporary recovery resources. Verify the original source still exists and the recovery server no longer incurs charges.

## Check the recovered point

Before the managed drill, confirm the [permissions](#retention-cost-and-access) and [private restore procedure](#managed-staging-restore-drill). Use two **confirmed** fictional order markers. Keep other writers quiet through baseline capture and the chosen point. After the first order and its receipts commit, before the second, use a private staging runner with a protected libpq service entry for the read-only source observer. Keep evidence outside source control. Use the same PostgreSQL major and UTC session settings on both hosts.

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$baseline = Join-Path (Read-Host 'Restricted evidence directory') "baseline-$([guid]::NewGuid()).json"
psql 'service=retailflow-staging-observer sslmode=verify-full' -X -qAtw -v ON_ERROR_STOP=1 `
    -f scripts/postgres-restore-check.sql | Set-Content -LiteralPath $baseline -Encoding utf8
Get-Date -AsUTC -Format o
```

Choose the recorded point before committing the second marker. Follow the portal steps above only with explicit approval for the new server. Transfer the baseline securely to the recovery runner. Confirm public network access is disabled, check the restored server ID, DNS and target subnet, and use an observer with read privileges on the recovered tables. Configure a protected `PGPASSFILE` and trusted system CAs. Do not set `PGHOSTADDR`, `PGSERVICE` or `PGPASSWORD`.

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$subscription = [guid](Read-Host 'Approved staging subscription ID')
$recoveryGroup = Read-Host 'Isolated recovery group'
$recoveryName = Read-Host 'New recovery server name'
$recovered = az postgres flexible-server show --subscription $subscription -g $recoveryGroup -n $recoveryName `
    --query '{id:id,host:fullyQualifiedDomainName,public:network.publicNetworkAccess,subnet:network.delegatedSubnetResourceId,state:state}' -o json | ConvertFrom-Json
if ($recovered.public -ne 'Disabled' -or !$recovered.subnet -or $recovered.state -ne 'Ready') { throw 'Hold recovery verification' }
$recovered
./scripts/test-staging-recovery.ps1 -SourceHost (Read-Host 'Original staging server FQDN') `
    -RecoveryHost $recovered.host -Observer (Read-Host 'Recovery observer login') `
    -BeforeOrder ([guid](Read-Host 'First order UUID')) -AfterOrder ([guid](Read-Host 'Second order UUID')) `
    -Baseline (Read-Host 'Restricted baseline JSON file')
```

The [read-only verifier](../scripts/test-staging-recovery.ps1) checks that only the first marker exists, migration order, validated constraints, totals, sampled rows and inventory invariants. Aggregate and sample equality cannot establish full row equivalence. Record provisioning duration separately from SQL verification time. Leave both servers intact for the approved owner. The local automated tests use simulated psql results.

## Recovery evidence

The [December 26, 2026 logical restore rehearsal](postgresql-restore-test.md#p189-separate-server-rehearsal) passed with separate source and recovery servers on PostgreSQL 18.7 and 19.0. On 18.7, the archive restored in 0.444 seconds and SQL verification took 0.244 seconds. All 20 migration IDs, representative order and inventory records, and confirmed sales matched. No invariant violations were found. These measurements cover a small local fixture.

Managed Azure PITR remains unverified. The workspace had no Azure CLI or approved private recovery runner. No Azure resources were created or changed.
