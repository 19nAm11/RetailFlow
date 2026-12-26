# PostgreSQL restore test

Run from the repository root with PowerShell 7.3+, Docker Desktop in Linux container mode, and the selected pinned PostgreSQL image already available locally. The seeded test also uses the repository SDK and `dotnet-ef` tool. Restore the local tool with `dotnet tool restore` if needed.

```powershell
pwsh -NoProfile -File scripts/test-postgres-restore.ps1
```

Use `-PostgresMajor 18` for the Azure deployment's configured major. The default is 19 for local development. Acquire the matching image by digest if it is missing.

```powershell
docker pull postgres@sha256:8b91ad9fee480dd9c050dd82285299bd6922db2a7cf19afb00fdb936ec561ce5
pwsh -NoProfile -File scripts/test-postgres-restore.ps1 -PostgresMajor 18
```

To verify a recent development or demo custom-format archive, supply its path and the SHA-256 recorded independently at backup time.

```powershell
pwsh -NoProfile -File scripts/test-postgres-restore.ps1 -Archive $archivePath -ExpectedSha256 $recordedSha256
```

Use archives from trusted backup storage. Match `-PostgresMajor` to the approved restore target. The script checks the supplied hash before starting Docker and again after copying the archive. The seeded test uses separate source and restore servers and transfers only a temporary fictional archive. All containers have networking disabled, no published ports and no host mounts. The restore only targets a new database inside the disposable recovery container. Cleanup stops the containers, removes their anonymous storage and deletes the temporary fictional archive. Keep real archive reports in restricted operations storage. [Backup policy](postgresql-backups.md)

## Rehearsal evidence

On **2026-12-25 at 07:18 UTC**, the default test passed on Windows with Docker Desktop and the pinned PostgreSQL 19.0 Alpine image. No existing archive was found in the workspace backup folder or a configured backup directory. The test created a fresh archive from a newly migrated, fictionally seeded source inside the isolated container. No active demo backup or database was accessed.

1. Started disposable PostgreSQL and waited for its local listener. Generated the release migration SQL, applied it to the source database and loaded the repository demo seed. Recorded a read-only source baseline.
2. Created a custom-format `pg_dump` archive, computed its SHA-256, and checked its table of contents with `pg_restore --list`. The archive was temporary and removed with the container.
3. Created a fresh restore database from `template0`. Ran `pg_restore` with `--single-transaction --exit-on-error --no-owner --no-privileges`.
4. Compared all 20 migration IDs and the data checks with the source. Verified four validated inventory constraints and compared a SHA-256 digest of up to 50 representative rows each from inventory, orders, and order lines. The restored source and target digests matched.
5. Verified 3 stores, 3 products, 4 inventory balances, 2 orders, 2 lines, 2 reservation rows, 7 movements, 7 outbox events, and USD 25.00 in confirmed sales. Checked balance bounds, pending reservation totals, missing reservation links, movement bounds, and order totals against historical line prices. All five violation counts were zero. Docker cleanup completed.

| Phase | Measured duration |
| --- | ---: |
| Container startup and listener readiness | 8.862 s |
| Archive creation | 0.378 s |
| `pg_restore` execution | 0.393 s |
| Restored database verification | 0.207 s |
| End to end before cleanup, including build, migration and seed | 24.949 s |

A separate invocation with an incorrect SHA-256 failed before Docker startup. The restored fixture contained only terminal orders and no consumer receipts. The reservation check therefore verified released holds and retained links for this fixture. A supplied archive can exercise positive pending balances and consumer history.

### P189 separate-server rehearsal

On **2026-12-26 UTC**, the seeded command passed on PostgreSQL 18.7 and 19.0. Both runs restored the checksum-verified archive into a separate disposable PostgreSQL server. The source and target matched across all 20 migration IDs, four validated inventory constraints, the representative record digest, two orders, four inventory balances, seven movements and USD 25.00 in confirmed sales. All five violation counts were zero. This exercised the logical restore path and left active databases untouched.

| Version | Started UTC | `pg_dump` | `pg_restore` | SQL verification | End to end before cleanup |
| --- | --- | ---: | ---: | ---: | ---: |
| 18.7 | 01:44:57 | 0.381 s | 0.444 s | 0.244 s | 28.487 s |
| 19.0 | 01:45:26 | 0.379 s | 0.432 s | 0.212 s | 17.864 s |

The supplied-archive test rejected an incorrect SHA-256 before container startup. It then restored the independently checksummed fictional PostgreSQL 18.7 archive in 0.443 seconds of `pg_restore` and verified 20 migrations, two orders and zero invariant violations.

The local machine-readable reports are `TestResults/azure-recovery/postgres-18.json`, `postgres-19.json` and `postgres-18-supplied.json`. The results do not establish Azure backup or recovery time. [Managed Azure recovery drill](azure-postgresql-recovery.md#managed-staging-restore-drill)

## Limits

The seeded run verifies this repository's current logical dump and restore flow with a small dataset on one disposable server. The durations are observations from that run. They do not establish cloud recovery time or data-loss targets. For a supplied archive, the test reports covered schema, representative record digest, counts, totals, and invariants. Compare its output with evidence from the backup point to establish that it recovered the intended records. The script does not restore roles or grants, exercise application authorization, reconcile live RabbitMQ deliveries, or test managed snapshots and point-in-time recovery. Those steps belong to a separately approved environment rehearsal. Restoring over an active demo database is outside this test and requires explicit authorization and a verified backup.
