# PostgreSQL backups and recovery verification

PostgreSQL is RetailFlow's source of truth for orders, inventory, reservations, identity access records, outbox events, consumer receipts, and analytics projections. A logical dump captures one database at a consistent snapshot. Plan separate recovery for Keycloak, RabbitMQ, deployment configuration, and secrets. Manage database roles and passwords through the approved provisioning and secret stores. [PostgreSQL logical backups](https://www.postgresql.org/docs/19/backup-dump.html) · [RetailFlow infrastructure access](infrastructure-access.md)

## Backup policy

| Environment | Frequency | Storage and retention |
| --- | --- | --- |
| Development with data worth preserving | Create a logical dump each day the database is used and immediately before a migration, container/volume upgrade, or reset. | Keep the latest seven daily copies and pre-change copies for 14 days. Store them outside the repository and outside the database volume, in an owner-only directory on an encrypted filesystem. Keep an encrypted off-device copy when the data must survive workstation loss. |
| Azure staging and demo | Check the available PITR window and backup inventory daily and before schema changes. Take a verified logical dump when the required recovery point cannot be confirmed or needs independent retention. | The template sets 14 days of managed backup history. Keep approved pre-change logical dumps in protected storage for 30 days unless an incident requires a retention hold. [Azure policy and costs](azure-postgresql-recovery.md#retention-cost-and-access) |

These are starting policies for development and demos. Assign a backup owner and alert on job failure, an overdue backup, or an advancing gap between current time and the latest restorable point. Retain a known-good copy when verification fails. Test development recovery after changing PostgreSQL versions or the backup procedure. Rehearse cloud recovery monthly and before relying on a new backup configuration. Track the recovered UTC point and measured time to restore and validate.

## Development logical dump

Use `pg_dump`, `pg_restore`, `psql`, and `createdb` from a PostgreSQL client release compatible with the source and target. For this repository's PostgreSQL 19 development environment, use version 19 clients. Configure a libpq service named `retailflow-backup` with the intended host, port, database, and dedicated backup identity. That identity needs enough read access to dump all database objects and data, including sequences, with no schema or data mutation permissions. Resolve any permission or row-security errors before accepting the dump. Keep credentials in an approved secret store or an access-controlled libpq password file outside the workspace. For remote connections verify the server identity with `sslmode=verify-full` and a trusted CA. [PostgreSQL client connection parameters](https://www.postgresql.org/docs/19/libpq-connect.html) · [PostgreSQL password files](https://www.postgresql.org/docs/19/libpq-pgpass.html)

Set `RETAILFLOW_BACKUP_DIRECTORY` to an existing private encrypted directory. Run from PowerShell. The custom-format archive contains application data in readable form for anyone who can decrypt its storage. A unique partial filename prevents a failed dump from appearing complete. Record the resulting SHA-256 and size in a protected backup record alongside the source, UTC start and finish times, archive destination, client/server versions, job result, and release identifier. Verify the checksum after copying the archive. The checksum detects corruption when compared with the protected original record.

```powershell
$backupDirectory = Get-Item -LiteralPath $env:RETAILFLOW_BACKUP_DIRECTORY -ErrorAction Stop
if (!$backupDirectory.PSIsContainer) { throw 'Configure a private backup directory first.' }
$backupId = '{0}-{1}' -f [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssZ'), [Guid]::NewGuid().ToString('N')
$archive = Join-Path $backupDirectory.FullName "retailflow-$backupId.dump"
$partial = "$archive.partial"

pg_dump --no-password --format=custom --dbname 'service=retailflow-backup' --file $partial
if ($LASTEXITCODE -ne 0) { throw 'Dump failed. Keep the previous backup and investigate.' }
pg_restore --list $partial | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Archive catalog could not be read.' }
Move-Item -LiteralPath $partial -Destination $archive -ErrorAction Stop
Get-Item -LiteralPath $archive | Select-Object Name, Length
Get-FileHash -LiteralPath $archive -Algorithm SHA256
```

This sequence verifies that the dump completed and its table of contents can be read. It does not verify that the data can be restored. Handle failed `.partial` files as sensitive data and remove them under the same retention policy. Keep dumps and manifests out of Git, build artifacts, chat, and shared folders. [PostgreSQL pg_dump](https://www.postgresql.org/docs/19/app-pgdump.html) · [PostgreSQL pg_restore](https://www.postgresql.org/docs/19/app-pgrestore.html)

## Cloud demo with managed PostgreSQL

Use the [Azure Flexible Server recovery runbook](azure-postgresql-recovery.md) for the configured backup policy, permissions, cost and private staging PITR drill. The selected Burstable tier uses automated backups. For a portable archive, use the logical dump procedure above with an approved Azure backup service and clients compatible with the hosted PostgreSQL major.

## Verify recovery in an isolated target

For a logical dump, select the archive and compare its SHA-256 with the protected record before loading it. Point `retailflow-restore-admin` at a disposable PostgreSQL cluster, using a maintenance identity that can create a new database there. Keep RetailFlow hosts, RabbitMQ consumers, and outbound identity/email services disconnected from the rehearsal environment. This step creates a database and restores objects and data into it.

```powershell
# $archive is the selected, checksum-verified dump path.
$restoreDatabase = 'retailflow_restore_' + [Guid]::NewGuid().ToString('N')
$restoreTarget = "service=retailflow-restore-admin dbname=$restoreDatabase"
createdb --no-password --maintenance-db 'service=retailflow-restore-admin' --template template0 $restoreDatabase
if ($LASTEXITCODE -ne 0) { throw 'Could not create a fresh restore database.' }
pg_restore --no-password --single-transaction --exit-on-error --no-owner --no-privileges --dbname $restoreTarget $archive
if ($LASTEXITCODE -ne 0) { throw 'Restore failed. Keep the source and backup intact.' }
```

1. Confirm the target identity, migration IDs, expected schema, and required extensions. With logical restores, intentionally skipping archive ownership and privileges means ownership and application access must be re-established. Apply the repository's [role provisioning](../scripts/database-roles.sql) as the restore operator and [runtime grants](../scripts/database-runtime-grants.sql) as the migrator in the target. For managed restores review grants, network settings, and credentials before connecting a host.
2. Compare counts and representative records for stores, products, inventory, orders, order lines, and movements against evidence for the backup point. Use a quiesced source for direct count comparisons. A live source may advance after the backup snapshot. Check that there are zero inventory rows with negative on-hand or reserved units, or reserved units above on-hand. Reconcile pending reservation quantities with inventory and confirmed sales with the stored order-line price snapshots. Record any differences and investigate before declaring recovery. [Inventory and order invariants](database.md)
3. Run API readiness and representative authorized reads against the isolated target. Confirm cross-store access is denied. Before reconnecting any Worker or broker, reconcile outbox publication state, queued deliveries, and consumer receipts. A PostgreSQL restore can put these systems at different points in time. Preserve event IDs and receipts, and review any replay or analytics repair separately. [Event recovery](event-recovery.md) · [Analytics rebuild](analytics-rebuild.md)
4. Record the backup or snapshot ID, requested and recovered UTC points, restore start and finish, validation results, discrepancies, and approver. Mark recovery verified only after the checks pass. Cutover, restoring over an existing database, and deleting a restore target are separately authorized operations. [Incident runbook](runbook.md)

### Local rehearsal evidence

A repeatable [disposable restore test](postgresql-restore-test.md) accepts a checksum-verified archive or creates a fresh fictional backup, and records the observed restore duration and invariants.

A custom archive of the fictional demo seed was restored to a fresh database in disposable PostgreSQL 19. Source and restore matched on 20 migrations, 3 stores, 3 products, 4 inventory balances, 2 orders, 2 order lines, 7 movements, and USD 25.00 in confirmed sales. The restored inventory had zero balance violations. This rehearsal covered the logical dump, archive listing, restore, and database reconciliation. Cloud restore and application authorization checks require a separate rehearsal in the target environment.
