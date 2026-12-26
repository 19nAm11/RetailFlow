# Local configuration

See [API request limits](api-request-limits.md) for per-instance defaults, `RateLimits__*` overrides and proxy considerations.

For a complete browser sign-in with the local development identity provider, follow the [local sign-in quickstart](local-sign-in.md). See [secret management](secret-management.md) for private local storage, cloud references, rotation and response.

The API validates database, authentication, and operational options before serving requests. The Worker validates database, messaging, and operational options before starting. These configuration checks run without connecting to PostgreSQL, RabbitMQ, or an identity provider. See the [environment matrix](environments.md) for the additional Azure startup requirements and the [OIDC setup](oidc-authentication.md#environment-settings) for local and hosted identity settings.

Use the [local PostgreSQL guide](local-postgresql.md) to start the database and verify it with `psql`. The [local RabbitMQ guide](local-rabbitmq.md) covers the broker and the Worker's AMQP URI. The [local Redis guide](local-redis.md) covers the optional Redis profile.

| JSON and User Secrets key | Environment variable | Required by | Value |
| --- | --- | --- | --- |
| `Cors:AllowedOrigins:0` | `Cors__AllowedOrigins__0` | API, optional | Exact HTTPS origin for a separate browser client. Same-origin hosting needs no grant. [Environment defaults and TLS](http-security.md) |
| `Database:ConnectionString` | `Database__ConnectionString` | API and Worker | PostgreSQL key/value connection string containing `Host` and `Database`. An explicit `Port` must be between `1` and `65535`. Use credentials appropriate to each host. |
| `Authentication:Authority` | `Authentication__Authority` | API | Absolute HTTPS issuer URL without embedded credentials, a query, or a fragment. |
| `Authentication:Audience` | `Authentication__Audience` | API | Nonblank API audience configured by the identity provider. |
| `Authentication:AdminMfaAcr` | `Authentication__AdminMfaAcr` | Optional | Exact signed `acr` value for the configured issuer. Use `urn:retailflow:acr:mfa` with the documented local Keycloak flow. |
| `Authentication:AdminMfaTimestampClaim` | `Authentication__AdminMfaTimestampClaim` | Optional | HTTPS claim name for verified MFA time in Unix seconds, as configured in the hosted Auth0 Action. Configure one MFA setting per environment. Admin permissions are denied when both are unset. |
| `Messaging:ConnectionUri` | `Messaging__ConnectionUri` | Worker | Absolute `amqp://` or `amqps://` URI with a broker host. URL-encode reserved characters in credentials and virtual hosts. |
| `Messaging:ConsumerPrefetch` | `Messaging__ConsumerPrefetch` | Optional | Unacknowledged delivery limit per audit subscription. Range `1-100`. Default `10`. |
| `Redis:Enabled` | `Redis__Enabled` | Optional | Boolean. Defaults to `false` in both hosts. |
| `Redis:ConnectionString` | `Redis__ConnectionString` | Redis opt-in | Nonblank when `Redis:Enabled` is `true`. Use `127.0.0.1:6379` for the default local instance. |
| `Redis:CatalogNamespace` | `Redis__CatalogNamespace` | API Redis opt-in | Use 1 to 64 ASCII letters, digits, hyphens, or underscores. Share the namespace across API replicas of the same deployment and PostgreSQL database. Use a distinct namespace for every other deployment or database. |
| `Operations:ReservationLifetimeMinutes` | `Operations__ReservationLifetimeMinutes` | Optional | Positive integer. Default `15`. |
| `Operations:ExpiryPollIntervalSeconds` | `Operations__ExpiryPollIntervalSeconds` | Optional | `1–59` seconds to keep the polling interval below the 60-second expiry visibility target. Default `5`. |
| `Operations:ExpiryBatchSize` | `Operations__ExpiryBatchSize` | Optional | `1-500` order candidates per Worker poll. Default `50`. |
| `Operations:OutboxBatchSize` | `Operations__OutboxBatchSize` | Optional | Maximum outbox rows claimed per poll. Range `1–100`. Default `50`. |
| `Operations:OutboxPollIntervalSeconds` | `Operations__OutboxPollIntervalSeconds` | Optional | Seconds between outbox batches. Range `1–60`. Default `1`. |
| `Operations:OutboxMaxAttempts` | `Operations__OutboxMaxAttempts` | Optional | Delivery attempts per event before quarantine. Range `1–50`. Default `10`. |

## Development with PowerShell and User Secrets

Use distinct restricted database logins for API and Worker and keep the migration and topology credentials in the operator's private store. Follow [infrastructure provisioning](infrastructure-access.md). Both host projects already have separate `UserSecretsId` values. Run these commands from the repository root. Enter actual values at the prompts. `-MaskInput` keeps credentials out of the visible terminal input, and the pipeline sends them to the CLI through standard input. User Secrets are stored outside the repository in a local, unencrypted file intended for development. [Microsoft User Secrets documentation](https://learn.microsoft.com/en-us/aspnet/core/security/app-secrets?view=aspnetcore-10.0)

```powershell
$api = 'src/RetailFlow.Api/RetailFlow.Api.csproj'
$worker = 'src/RetailFlow.Worker/RetailFlow.Worker.csproj'

@{
    'Database:ConnectionString' = Read-Host 'API PostgreSQL connection string' -MaskInput
    'Authentication:Authority' = Read-Host 'OIDC authority URL'
    'Authentication:Audience'  = Read-Host 'API audience'
} | ConvertTo-Json -Compress | dotnet user-secrets set --project $api

@{
    'Database:ConnectionString' = Read-Host 'Worker PostgreSQL connection string' -MaskInput
    'Messaging:ConnectionUri'   = Read-Host 'RabbitMQ connection URI' -MaskInput
} | ConvertTo-Json -Compress | dotnet user-secrets set --project $worker
```

In each host's terminal, set the environment before running it.

```powershell
$env:DOTNET_ENVIRONMENT = 'Development'
dotnet run --project src/RetailFlow.Api/RetailFlow.Api.csproj
```

```powershell
$env:DOTNET_ENVIRONMENT = 'Development'
dotnet run --project src/RetailFlow.Worker/RetailFlow.Worker.csproj
```

After migrations are applied, the Worker starts checking for expired reservations at startup and polls at the configured interval. Expiry uses PostgreSQL and continues for disabled stores. Check the Worker log for expired orders and use the order detail endpoint or the inventory movement list with `kind=expire` to inspect committed results. [Database transaction details](database.md#transactions-and-invariant-enforcement)

## Seed development access records

Apply the [EF Core migrations](ef-core.md#design-time-and-migrations) to a dedicated, disposable PostgreSQL database. The access seed requires an explicit database comment. Apply the comment only to a database created for development fixtures. From the repository root, run the seed script with `psql` on your path. The `Read-Host` prompts take the exact issuer and five distinct subjects from your development identity provider. To exercise database relationships alone, use the synthetic issuer `https://identity.example.invalid` and five distinct sample subjects.

```powershell
$env:RETAILFLOW_DEMO_ISSUER = Read-Host 'Development issuer'
$env:RETAILFLOW_DEMO_ADMIN_SUBJECT = Read-Host 'Admin subject'
$env:RETAILFLOW_DEMO_MANAGER_SUBJECT = Read-Host 'Manager subject'
$env:RETAILFLOW_DEMO_ASSOCIATE_SUBJECT = Read-Host 'Associate subject'
$env:RETAILFLOW_DEMO_VIEWER_SUBJECT = Read-Host 'Viewer subject'
$env:RETAILFLOW_DEMO_DISABLED_SUBJECT = Read-Host 'Disabled user subject'

$fixtureDatabase = 'retailflow_access_demo' # Use the disposable database you created and migrated.
psql -X -W -h 127.0.0.1 -p 15432 -U retailflow -d $fixtureDatabase -v ON_ERROR_STOP=1 `
    -c "COMMENT ON DATABASE retailflow_access_demo IS 'RetailFlow disposable development access v1'"
psql -X -W -h 127.0.0.1 -p 15432 -U retailflow -d $fixtureDatabase -f scripts/seed-dev-access.sql
```

Use the host port, database, and username from your local PostgreSQL setup. `psql` prompts for the local database password. The subjects identify accounts that already exist with the provider. The script creates only local application records.

| Fixture | Access records |
| --- | --- |
| Admin | Global Admin grant. Historical reads require verified MFA assurance. |
| Manager | Manager assignments for active `DEMO-NORTH` and disabled `DEMO-CLOSED`. Only `DEMO-NORTH` grants staff permissions. |
| Associate | Associate assignment for active `DEMO-SOUTH`. |
| Viewer | Viewer assignment for `DEMO-NORTH` and a revoked assignment for `DEMO-SOUTH`. |
| Disabled user | Disabled account with a preserved `DEMO-NORTH` assignment. |

Rerunning the seed with the same identities preserves existing roles, revocations, and store states. Keep each fixture tied to its original issuer and subject. A conflicting fixture ID or identity rolls back the seed transaction.

## Environment variables and deployment

Use [.env.example](../.env.example) as the key reference when configuring your shell, a container environment, or deployment secret references. The .NET hosts read process environment variables. A `.env` file alone does not populate them. Environment variables override appsettings and Development User Secrets. Remove an empty environment override if you intend to rely on User Secrets. [Microsoft configuration documentation](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/configuration/?view=aspnetcore-10.0)

Keep real credentials in User Secrets, an ignored local file used by your launcher, or a deployment secret store. The checked-in appsettings contain only empty values for required settings. Host failures emit a safe failure category. Check the configuration names and rules above privately. Disable `Include Error Detail`, `Log Parameters` and `Persist Security Info` in PostgreSQL connection strings. See [operational logging](operational-logging.md). An unset operational setting uses its default, and an empty or nonnumeric override fails validation.
