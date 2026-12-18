# EF Core persistence

`RetailFlowDbContext` lives in Infrastructure. Its entity configuration classes map reference data, access records, inventory, orders, order event history, reservations, outbox events, and consumer receipts to the `retailflow` schema. The API and Worker both register the context as scoped and use `Database:ConnectionString`. Domain carries no EF Core dependency.

Npgsql retries recognized transient database failures up to three times with at most two seconds between attempts. Code that owns an explicit transaction must run the entire transaction through the EF execution strategy. Both hosts leave schema updates to the migration tool. [EF Core connection resiliency](https://learn.microsoft.com/ef/core/miscellaneous/connection-resiliency)

## Design time and migrations

From the repository root, restore the repository's `dotnet-ef` tool. The design-time factory loads the API's configuration, including its User Secrets in Development. Set `Database__ConnectionString` in the environment or follow the [API User Secrets instructions](local-configuration.md#development-with-powershell-and-user-secrets). EF commands can create the context without API authentication or Worker messaging settings. [EF Core design-time context creation](https://learn.microsoft.com/ef/core/cli/dbcontext-creation)

```powershell
dotnet tool restore
$project = 'src/RetailFlow.Infrastructure/RetailFlow.Infrastructure.csproj'
$startup = 'src/RetailFlow.Api/RetailFlow.Api.csproj'
dotnet ef dbcontext info --context RetailFlowDbContext --project $project --startup-project $startup -- --environment Development
```

The `InitialReferenceAndAccess` migration creates the `retailflow` schema and the five mapped reference and access tables. `AddProductCatalogDetails` extends `products` and preserves existing IDs, SKUs, names, and creation times. Existing products start inactive after this migration, with a USD 0.00 placeholder price and `updated_at` set to `created_at`. Review their prices before activating them. `AddInventoryBalances` creates `inventory` with one row per store and product pair. `AddInventoryMovements` adds the movement history table and its append-only trigger. `AddStockReservations` adds orders, order items, and reservation links, with triggers protecting terminal orders and immutable line data. `AddOutboxAndProcessedMessages` adds event envelopes, delivery metadata, and consumer receipts. `AddPersistentIdempotency` adds scoped claims, immutable responses, and order ownership checks. EF Core records applied migrations in `retailflow.__ef_migrations_history`. Review the generated SQL, then apply the migrations to the database selected by `Database:ConnectionString`.

```powershell
dotnet ef migrations script --idempotent --context RetailFlowDbContext --project $project --startup-project $startup -- --environment Development
dotnet ef database update --context RetailFlowDbContext --project $project --startup-project $startup -- --environment Development
```

Scaffold future migrations with `dotnet ef migrations add <Name>` and `--output-dir Persistence/Migrations` using the same project, startup project, context, and environment.

`AddOrderEventHistory` creates and backfills the append-only business history for orders. It recovers correlations where the original audit records are available. Apply it before starting the updated API and Worker. [Order event history](database.md#order-event-history)

`HardenExternalIdentityAccess` applies exact PostgreSQL comparisons to issuer, subject, and role values, and validates account timestamps and required identity fields. Apply it before running the [development access seed](local-configuration.md#seed-development-access-records).

`HardenSchemaIntegrity` adds scoped movement links, audit and retention guards, and cursor indexes listed in the [database guide](database.md#indexes). Existing unlinked movements retain their original data. A downgrade with linked movements fails before removing the link columns.

`GuardDisabledStoreOperations` installs the active-store guards for order intake, manual order closure, and stock adjustment records. It maps PostgreSQL's existing `xmin` system column as the store's optimistic concurrency token. Apply the migration before deploying the store PATCH endpoint.

## Initial migration review

`20261208183640_InitialReferenceAndAccess` is the first migration. Its forward operations create the schema, migration history, and the `stores`, `products`, `users`, `store_memberships`, and `access_audit` tables. The SQL adds canonical code and SKU checks, unique identity and catalog keys, restrictive membership and audit foreign keys, and five secondary indexes for lookup and history.

The full bootstrap starts at migration `0` and applies the reviewed migration chain. The later steps introduce order and inventory history, messaging, idempotency, and retention safeguards. The product pricing step backfills existing products, and schema hardening replaces the earlier store-only order index and movement-kind check. The full script checks the migration history before applying each step.

```powershell
New-Item -ItemType Directory -Force artifacts/migration-review | Out-Null
dotnet ef migrations has-pending-model-changes --context RetailFlowDbContext --project $project --startup-project $startup -- --environment Development
dotnet ef migrations script 0 InitialReferenceAndAccess --context RetailFlowDbContext --project $project --startup-project $startup --output artifacts/migration-review/first-migration.sql -- --environment Development
dotnet ef migrations script 0 --idempotent --context RetailFlowDbContext --project $project --startup-project $startup --output artifacts/migration-review/full-schema.sql -- --environment Development
```

`first-migration.sql` is for a database with no migration history. Use the full migration chain for a database that will run the current application. The [disposable demo procedure](local-postgresql.md#create-and-seed-the-disposable-demo) provisions a separate local database for example data.

## PostgreSQL tests

Start a Docker engine running Linux containers and verify access with `docker info`. The PostgreSQL suite uses Testcontainers locally and in CI. It starts one `postgres:19.0-bookworm` container on a Docker-assigned port with a generated password. Each scenario gets its own randomly named database created from `template0`. The fixture drops that database after the scenario, then removes the container at the end of the suite. Leave the Testcontainers Resource Reaper enabled so Docker resources are also collected after interrupted runs. [Testcontainers PostgreSQL module](https://dotnet.testcontainers.org/modules/postgres/)

The tests migrate an empty database, check the actual tables and EF history, and verify that a second migration run has nothing to apply. They also verify database isolation and cleanup, PostgreSQL uniqueness, foreign keys and check constraints, exact USD prices and order snapshots, store and order relationships, and transaction behavior.

```powershell
Remove-Item Env:RETAILFLOW_TEST_POSTGRES -ErrorAction SilentlyContinue
dotnet restore RetailFlow.slnx --locked-mode
dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj --configuration Release --no-restore --filter 'Category=PostgreSql' --logger 'trx;LogFileName=postgresql.trx' --results-directory TestResults/postgresql
```

With Docker unavailable, you can explicitly set `RETAILFLOW_TEST_POSTGRES` to a connection string for a dedicated disposable PostgreSQL test server. The connection role needs `CREATEDB`. Run the same commands and omit the `Remove-Item` line until the run finishes. This mode exercises PostgreSQL behavior and uses the same per-scenario database cleanup. The [contribution guide](../CONTRIBUTING.md#pull-request-checks) has the full CI commands.
