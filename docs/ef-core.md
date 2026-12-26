# EF Core persistence

`RetailFlowDbContext` lives in Infrastructure. Its entity configuration classes map reference data, access records, inventory, orders, order event history, reservations, outbox events, and consumer receipts to the `retailflow` schema. The API and Worker both register the context as scoped and use `Database:ConnectionString`. Domain carries no EF Core dependency.

Npgsql retries recognized transient database failures up to three times with at most two seconds between attempts. Code that owns an explicit transaction must run the entire transaction through the EF execution strategy. Both hosts leave schema updates to the migration tool. [EF Core connection resiliency](https://learn.microsoft.com/ef/core/miscellaneous/connection-resiliency)

## Design time and migrations

For a hosted release, use the [separate migration deployment procedure](database-migration-deployment.md). The interactive commands below are for design-time and local development.

From the repository root, restore the repository's `dotnet-ef` tool. The design-time factory loads the API's configuration, including its User Secrets in Development. Set `Database__ConnectionString` in the environment or follow the [API User Secrets instructions](local-configuration.md#development-with-powershell-and-user-secrets). EF commands can create the context without API authentication or Worker messaging settings. [EF Core design-time context creation](https://learn.microsoft.com/ef/core/cli/dbcontext-creation)

```powershell
dotnet tool restore
$project = 'src/RetailFlow.Infrastructure/RetailFlow.Infrastructure.csproj'
$startup = 'src/RetailFlow.Api/RetailFlow.Api.csproj'
dotnet ef dbcontext info --context RetailFlowDbContext --project $project --startup-project $startup -- --environment Development
```

The `InitialReferenceAndAccess` migration creates the `retailflow` schema and the five mapped reference and access tables. `AddProductCatalogDetails` extends `products` and preserves existing IDs, SKUs, names, and creation times. Existing products start inactive after this migration, with a USD 0.00 placeholder price and `updated_at` set to `created_at`. Review their prices before activating them. `AddInventoryBalances` creates `inventory` with one row per store and product pair. `AddInventoryMovements` adds the movement history table and its append-only trigger. `AddStockReservations` adds orders, order items, and reservation links, with triggers protecting terminal orders and immutable line data. `AddOutboxAndProcessedMessages` adds event envelopes, delivery metadata, and consumer receipts. `AddPersistentIdempotency` adds scoped claims, immutable responses, and order ownership checks. EF Core records applied migrations in `retailflow.__ef_migrations_history`. Review the generated SQL, then apply the migrations to the database selected by `Database:ConnectionString` with the separate `retailflow_migrator` login. Apply [runtime grants](../scripts/database-runtime-grants.sql) before starting the API or Worker. See [database provisioning](infrastructure-access.md#manual-or-hosted-provisioning).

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

Start a Docker engine running Linux containers and verify access with `docker info`. The PostgreSQL suite uses Testcontainers locally and in CI. It starts one `postgres:19.0-alpine3.25` container on a Docker-assigned port with a generated password. Each scenario gets its own randomly named database created from `template0`. The fixture drops that database after the scenario, then removes the container at the end of the suite. Leave the Testcontainers Resource Reaper enabled so Docker resources are also collected after interrupted runs. [Testcontainers PostgreSQL module](https://dotnet.testcontainers.org/modules/postgres/)

Use the [PostgreSQL fixture](../tests/RetailFlow.IntegrationTests/PostgreSqlTestDatabase.cs) with the `PostgreSqlTestCollection` collection and `Category=PostgreSql` trait.

- For API and current-schema tests, call `RunMigratedAsync`. It creates a fresh database, applies the real EF migration chain and supplies a context and cancellation token. For migration history, upgrades and tests that need separate context options, use `RunAsync` and select the initial schema explicitly. Never use `EnsureCreated` or the EF Core InMemory provider for these tests.
- The [shared API factory](../tests/RetailFlow.IntegrationTests/PostgreSqlApiFactory.cs) starts the production ASP.NET Core request pipeline in TestServer with the scenario connection string. Requests resolve their own database contexts. Test configuration supplies local OIDC discovery and an ephemeral public key. Signature checks, application policies and PostgreSQL membership resolution remain enabled.
- Seed only the required rows. Use [SeedId](../tests/RetailFlow.IntegrationTests/SeedId.cs) with stable fictional issuer/subject pairs, store codes, SKU values or order labels. Use explicit UTC instants and decimal prices. New keys for additional records must use distinct labels. Database names and signing keys stay unique. Leave server-generated IDs and database-clock decisions to the application.
- Verify HTTP effects from another connection or a fresh no-tracking query. Keep transaction and lock tests on PostgreSQL. A test-wide rollback cannot clean up changes committed by independent API requests. Dispose clients, hosts, contexts and connections inside the callback. The fixture clears the scenario's pool when enabled and drops its database in `finally` with an independent cleanup timeout.

[Schema tests](../tests/RetailFlow.IntegrationTests/PostgreSqlSchemaTests.cs) check migration history, reruns and cleanup after success and failure. [API persistence tests](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.PostgreSql.cs) exercise simultaneous isolated hosts, read visibility before and after commit, rollback after unique, foreign-key and check violations, and order replay after access changes. [Reservation races](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.CheckpointFAcceptance.cs) reconcile both 20 and 500 independent requests with the database.

```powershell
Remove-Item Env:RETAILFLOW_TEST_POSTGRES -ErrorAction SilentlyContinue
dotnet restore RetailFlow.slnx --locked-mode
dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj --configuration Release --no-restore --filter 'Category=PostgreSql' --logger 'trx;LogFileName=postgresql.trx' --results-directory TestResults/postgresql
```

To focus on migration, isolation, transaction and API cases, replace the filter with `'FullyQualifiedName~PostgreSqlSchemaTests|FullyQualifiedName~ApiHostsWithIdentical|FullyQualifiedName~InventoryApiReadsOnly|FullyQualifiedName~InventoryConstraintFailure|FullyQualifiedName~RevokedAccessCannot|FullyQualifiedName~TwentyIndependentOrders'`.

An explicit `RETAILFLOW_TEST_POSTGRES` connection string replaces only the PostgreSQL container. Use only a dedicated disposable test server with `CREATEDB` and omit the environment removal step when using this override. Some tests with the PostgreSQL trait also start Redis or RabbitMQ containers and still require Docker. The [contribution guide](../CONTRIBUTING.md#pull-request-checks) has the full CI commands.
