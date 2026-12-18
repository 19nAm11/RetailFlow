# RetailFlow Checkpoint D validation

**Checkpoint D is PARTIAL.** The backend passed 257 automated tests and 62 expected live HTTP cases against PostgreSQL. A raw price with a nonzero sub-cent digit beyond .NET `decimal` precision was accepted. Real OIDC sign-in and MFA, the Testcontainers path, and the package advisory feed remain unverified on this host. Provider revocation of unexpired access tokens remains a missing requirement.

Review scope is P034–P046 in the repository root, covering the live store, product, identity, and authorization HTTP surface and its PostgreSQL state. This review used fictional accounts, stores, and catalog data. The audit treats real provider sign-in and provider-side credential revocation as separate from the API's validation of signed access tokens.

## Implemented API surface

| Area | Routes under `/api/v1` | Access |
| --- | --- | --- |
| Current identity | `GET /users/me` | A validated bearer token mapped to an enabled application account |
| Admin identity | `GET`, `POST /admin/users`; `GET /admin/users/{userId}` | Local Admin grant with configured MFA proof |
| Memberships | `GET`, `PUT`, `DELETE /admin/users/{userId}/store-memberships/{storeId}` | Local Admin grant with MFA |
| Stores | `GET`, `POST /stores`; `GET`, `PATCH /stores/{storeId}` | Directory and detail use visibility rules. Creation and PATCH require Admin with MFA |
| Global products | `GET`, `POST /products`; `GET`, `PATCH /products/{productId}` | Admin with MFA |
| Store reads | `GET /stores/{storeId}/products`, `GET /stores/{storeId}/products/{productId}`, `GET /stores/{storeId}/inventory/{productId}`, `GET /stores/{storeId}/orders/{orderId}` | Effective `StoreRead` for the route store |
| Order summary | `POST /analytics/orders/summary` | Effective `StoreRead` for every requested store |

Stores and products use PATCH with `isActive: false` for deactivation. PostgreSQL uniqueness covers normalized store codes and SKUs. Store deactivation suspends membership access. Product deactivation blocks new reservations at the database boundary while existing order references and price snapshots remain available. The [API contract](api-contract.md), [business rules](business-rules.md), [authorization rules](authorization.md), and [integration matrix](api-integration-matrix.md) define request shapes, status codes and ownership.

## Code and database review

| Area | Check |
| --- | --- |
| EF Core reads and pagination | Catalog and store reads project response fields. Offset-free pagination uses ordered keys with an ID tie-breaker and a protected cursor bound to the actor and query options. Scoped order detail filters by both store and order ID. |
| SQL input handling | EF expressions bind IDs and filter values. Admin membership SQL uses interpolated parameters. Dynamic sort choices are allowlisted, and product substring search escapes `%`, `_`, and `\` before PostgreSQL pattern matching. |
| Database constraints | Inspected unique keys for store code, SKU, external `(issuer, subject)`, and the user/store pair. Foreign keys retain order and scope relationships. Check constraints cover whole-cent persisted prices and stock bounds. Triggers protect existing order snapshots and serialize deactivation against new writes. |
| Authorization | Roles come from PostgreSQL. Signed token role claims do not grant permissions. The policy checks current account and store membership state. Store-scoped child reads use the authorized store ID. |
| Error handling | Expected client errors use `ProblemDetails` with stable codes and correlation IDs. A malformed route UUID returns `404`. Well-formed identifiers outside a caller's store scope return `403`. Unexpected exceptions use the global error handler. |
| Architecture | HTTP routes bind DTOs and policies. Domain classes express store, product, balance, and reservation rules. PostgreSQL-specific queries, migrations and transactions live in Infrastructure. The identity directory and store read queries are called through concrete Infrastructure services by the API. |

The migration chain contains 11 migrations. It starts with reference and access tables, adds catalog details, inventory, movement history, reservations, messaging, and idempotency, then adds schema hardening and two deactivation guards. `seed-dev-data.sql` creates synthetic identities under `https://retailflow-demo.invalid`, which is used by the fixture issuer below. For a real local OIDC account, use the separate access seed with the actual development issuer and subjects.

## Local infrastructure and configuration

| Component | Observed state |
| --- | --- |
| .NET | SDK `10.0.404`, matching `global.json`. The API targets .NET 10. |
| Docker Desktop | Compose CLI `5.8.1` is installed. The Docker engine pipe returned access denied. `docker compose --profile dev --profile redis config --quiet` succeeded with fictional values used only to render configuration. |
| PostgreSQL | Native `19.0` binaries are available under `C:\Program Files\PostgreSQL\19\bin`. The audit initialized isolated loopback clusters and the integration fixture created disposable databases. |
| Compose addresses | PostgreSQL binds to `127.0.0.1:15432` by default. RabbitMQ and Redis are optional profiles for this API review. |
| API settings | Required connection string, issuer, audience, and appropriate Admin MFA configuration come from the environment or development User Secrets. Checked-in appsettings keep connection and identity values blank. The project has no launch-settings port profile. |
| Local identity provider | No Keycloak listener was found on the documented local port `8443`. The development certificate trust check found no valid certificate. The fixture run uses the existing test discovery/JWKS handler with an ephemeral RSA key. |

## Automated commands and results

| Command or check | Observed result |
| --- | --- |
| `dotnet restore RetailFlow.slnx --locked-mode --disable-parallel -m:1 -v:minimal` | Exit `0`. The constrained host returned `NU1900` when retrieving package vulnerability data. |
| `dotnet build RetailFlow.slnx --configuration Release --no-restore -m:1` | Exit `0`, five `NU1900` warnings and zero errors. All five warnings were the advisory-data retrieval failure. |
| `dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj -c Release --no-build --no-restore --filter 'FullyQualifiedName~LiveEndpointsEnforceTheRoleMatrix'` | One failed fixture initialization, before endpoint assertions. Testcontainers could not open `npipe://./pipe/docker_engine`. |
| `dotnet test RetailFlow.slnx -c Release --no-build --no-restore -m:1` with `RETAILFLOW_TEST_POSTGRES` pointing to native disposable PostgreSQL | Baseline before the seed-guard fix passed all 196 integration and 60 unit tests, with zero failures and skips. |
| Full solution retest after the seed-guard fix, with `--logger 'trx;LogFilePrefix=checkpoint-d' --results-directory TestResults/checkpoint-d/final/full` | Exit `0`. **257 passed**, comprising 197 PostgreSQL/HTTP integration tests and 60 unit tests. Zero test failures and zero skips. |
| `dotnet ef database update --project src/RetailFlow.Infrastructure --startup-project src/RetailFlow.Api --configuration Release --no-build` | Applied all 11 migrations to two empty databases. EF's first lookup of the migration-history table logged a failed query on each empty database, then migration creation completed. |
| `dotnet ef migrations has-pending-model-changes --project src/RetailFlow.Infrastructure --startup-project src/RetailFlow.Api --configuration Release --no-build` | Exit `0`. EF reported no pending model changes. |
| `psql -X -v ON_ERROR_STOP=1 -f scripts/seed-dev-data.sql` | Rejected the unmarked database. Both runs after marking had 3 stores, 3 products, 5 users, 7 memberships and 2 orders. |
| `psql -X -v ON_ERROR_STOP=1 -f scripts/seed-dev-access.sql` after the fix | Rejected an unmarked database and left the user table empty. First and repeated runs in a marked database both had 5 users, 1 Admin, 3 stores and 6 memberships. |
| `dotnet format whitespace . --folder --verify-no-changes --include tests/RetailFlow.IntegrationTests/DevelopmentAccessSeedTests.cs tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj` and `git diff --check` | Exit `0`. |

VSTest warned that it used a private temporary artifact directory because `VSTEST_ARTIFACTS_DIRECTORY` was unset. TRX files were still written to the requested results directory. The advisory warning means package vulnerability verification was unavailable during this run. Evidence is under `TestResults/checkpoint-d/final/full` and `TestResults/checkpoint-d/testcontainers-attempt.trx`.

## Live HTTP verification

The actual preview listened at `http://127.0.0.1:5080`. The API served OpenAPI `3.1.1` with 17 paths at `http://127.0.0.1:5080/openapi/v1.json`. `GET /swagger/index.html` returned `404`. The preview ran the existing API entry point under Kestrel in Development and used native PostgreSQL with the fictional demo seed. The audit harness supplied HTTPS discovery and JWKS responses through the existing test backchannel. It signed five-minute fixture tokens in memory and exercised the API's actual JWT validation and database authorization. The preview and PostgreSQL were stopped at the end of the audit.

The final run made 62 HTTP requests with expectations and passed all 171 assertions. One additional exploratory price request reproduced the finding below. The smoke log is `TestResults/checkpoint-d/live/http-smoke.log`.

| Check | Observed outcome |
| --- | --- |
| Probes and OpenAPI | `200` from liveness, readiness, and the OpenAPI JSON |
| JWT validation | `401` for missing, malformed, expired, wrong-audience, wrong-issuer, and wrong-signature tokens. `200` for valid Admin, Manager, Associate, and Viewer profiles. `403` for unknown and disabled application accounts. |
| Store scope and writes | An assigned Viewer read North and received `403` for South. A Manager was denied on a disabled store while an MFA Admin could read it. Staff and Viewer writes returned `403`. Admin creation returned `201`, listing, lookup, update and deactivation returned `200`, normalized duplicate codes returned `409`, and invalid or missing IDs returned `404`. |
| Product reads and writes | Admin creation returned `201`; listing, lookup, update and deactivation returned `200`. Normalized duplicate SKUs returned `409`. An ordinary sub-cent price and invalid page or sort inputs returned `400`. Invalid and missing IDs returned `404`. The case-insensitive literal search, active filter, and cursor continuation returned the expected records. |
| Identity and membership | Provisioning returned `201` and duplicate identities returned `409`. A membership grant changed access on an already issued token from `403` to `200`. Revoking the membership returned `204`, then the same token received `403`. |
| Error responses and logs | Expected errors returned `application/problem+json` with the expected code and the same correlation ID in the body and header. A scan found zero JWT-shaped strings in the smoke log. EF logged expected database uniqueness conflicts as errors with redacted parameter values. |

The audit host denied writes to the default ASP.NET Core Data Protection key directory. The loopback fixture used its ephemeral provider for the tested cursors. For a persistent local or deployed instance, verify the service account can write the configured key ring and check cursor continuity after a restart.

### Confirmed seed defect and fix

Before the fix, running `scripts/seed-dev-access.sql` on an unmarked, disposable PostgreSQL database created five fictional users, including one Admin, three stores, and six memberships. A second run retained those counts. The access seed now requires a database comment set by the operator for a purpose-built disposable fixture database. The check runs inside the seed transaction before domain-table mutations. The regression test executes the exact guard SQL and verifies that an unmarked database is rejected and a deliberately marked database is accepted. [Local access seed](local-configuration.md#seed-development-access-records)

### Confirmed price precision defect

The live API returned `201` to an Admin `POST /api/v1/products` with raw JSON `{"sku":"QA-D-PRECISION","name":"Fictional precision probe","unitPrice":1.00000000000000000000000000001}` and returned the rounded price `1.0000000000000000000000000000`. The domain and PostgreSQL received an already rounded .NET `decimal`, so both accepted it as whole cents. The ordinary `12.501` negative case correctly returned `400`. The raw fractional-tail case remains open. Validate the original JSON number for exact whole-cent representation before materializing `decimal`, and add regression cases for both create and PATCH. Include positive exponent inputs that are exactly whole cents if numeric exponent syntax remains available.

## Missing requirements and remaining risks

| Item | Evidence and suggested follow-up |
| --- | --- |
| Real provider login, MFA, and logout | Signed fixture tokens exercise the API handlers and grant resolution. Complete a browser PKCE login, MFA ceremony, issuer/audience inspection, and logout check against the configured local Keycloak realm before treating provider integration as verified. |
| Revocation of an unexpired provider JWT | The API rechecks local account and membership state on every protected request. Its bearer pipeline has token validation and no provider-token denylist or account token cutoff. Implement the documented revocation checks and test individual revocation, cutoff handling, and unavailable revocation storage before deployment. [Revocation design](oidc-authentication.md#credential-revocation-and-release-checks) |
| Container and dependency security verification | The Docker engine and NuGet advisory feed were inaccessible to this process. Rerun CI with working engine and advisory-feed access. This audit does not establish package advisory status or a successful Testcontainers run. |
| Scope beyond Checkpoint D | Inventory mutation and movement routes, order mutations and order listing are planned in the API contract. Existing persistence tests exercise their constraints and policies. [Planned routes](api-contract.md#endpoints) |

## Reproduce manually with a development identity provider

### Start a disposable database and the API

1. Open PowerShell 7 in the repository root. With Docker Desktop available, configure a unique local `POSTGRES_PASSWORD` in `.env` using `.env.example` as the template. Start only `postgres` and create a new database for QA. Run the creation command once or use a new name for each run.

   ```powershell
   docker compose up -d --wait postgres
   $pgUser = 'retailflow' # Match POSTGRES_USER in your local configuration.
   $pgPort = 15432       # Match POSTGRES_PORT in your local configuration.
   docker compose exec -T postgres psql -X -U $pgUser -d postgres -v ON_ERROR_STOP=1 `
     -c 'CREATE DATABASE retailflow_checkpoint_d_manual TEMPLATE template0'
   ```

2. Start the local Keycloak realm from the repository setup. Use the realm's actual HTTPS discovery issuer. Create five fictional provider users and copy their exact `sub` values from Keycloak. Complete the development MFA flow for the Admin account. Save secrets in the current shell session only. [Keycloak setup](oidc-authentication.md#local-keycloak)

   ```powershell
   $issuer = 'https://localhost:8443/realms/retailflow-dev'
   $discovery = Invoke-RestMethod "$issuer/.well-known/openid-configuration"
   if ($discovery.issuer -cne $issuer) { throw 'Use the exact issuer from discovery.' }
   $env:Authentication__Authority = $issuer
   $env:Authentication__Audience = 'retailflow-api-local'
   $env:Authentication__AdminMfaAcr = 'urn:retailflow:acr:mfa'
   $env:Database__ConnectionString = Read-Host -MaskInput 'Connection string for the disposable QA database'
   # Shape: Host=127.0.0.1;Port=15432;Database=retailflow_checkpoint_d_manual;Username=retailflow;Password=<local password>
   dotnet tool restore
   dotnet ef database update --project src/RetailFlow.Infrastructure --startup-project src/RetailFlow.Api
   ```

3. Seed access records in the disposable database you just created. With the PostgreSQL client on `PATH`, use these prompts to avoid exposing provider credentials. The subjects are identifiers and the script only inserts RetailFlow records.

   ```powershell
   $env:RETAILFLOW_DEMO_ISSUER = $issuer
   $env:RETAILFLOW_DEMO_ADMIN_SUBJECT = Read-Host 'Fictional Admin subject'
   $env:RETAILFLOW_DEMO_MANAGER_SUBJECT = Read-Host 'Fictional Manager subject'
   $env:RETAILFLOW_DEMO_ASSOCIATE_SUBJECT = Read-Host 'Fictional Associate subject'
   $env:RETAILFLOW_DEMO_VIEWER_SUBJECT = Read-Host 'Fictional Viewer subject'
   $env:RETAILFLOW_DEMO_DISABLED_SUBJECT = Read-Host 'Fictional disabled subject'
   psql -X -W -h 127.0.0.1 -p $pgPort -U $pgUser -d retailflow_checkpoint_d_manual -v ON_ERROR_STOP=1 `
     -c "COMMENT ON DATABASE retailflow_checkpoint_d_manual IS 'RetailFlow disposable development access v1'"
   if ($LASTEXITCODE -ne 0) { throw 'Mark the disposable QA database before seeding.' }
   psql -X -W -h 127.0.0.1 -p $pgPort -U $pgUser -d retailflow_checkpoint_d_manual -f scripts/seed-dev-access.sql
   if ($LASTEXITCODE -ne 0) { throw 'Access seed failed.' }
   $env:DOTNET_ENVIRONMENT = 'Development'
   dotnet run --project src/RetailFlow.Api/RetailFlow.Api.csproj --no-launch-profile -- --urls http://127.0.0.1:5080
   ```

4. In another terminal, fetch the document and readiness probe. Preview OpenAPI in a browser or import the downloaded specification into a desktop API client. The repository maps the OpenAPI JSON at `/openapi/v1.json`.

   ```powershell
   $base = 'http://127.0.0.1:5080'
   Invoke-RestMethod "$base/health/live"
   Invoke-RestMethod "$base/health/ready"
   $spec = Join-Path $env:TEMP 'retailflow-openapi.json'
   Invoke-WebRequest "$base/openapi/v1.json" -OutFile $spec
   ```

### Obtain test tokens and send requests in Postman or Bruno

In **Postman Desktop**, choose **Import**, select the saved `retailflow-openapi.json` file, and import it as a collection. Set the base URL to `http://127.0.0.1:5080`. In the collection's **Authorization** tab choose **OAuth 2.0**, then **Authorization Code (With PKCE)** and `SHA-256`. From Keycloak discovery, use `authorization_endpoint` and `token_endpoint` for the Auth URL and Access Token URL. Use a dedicated public development client with Standard flow, registered **exactly** to the callback shown by Postman, and give that client the `retailflow-api-local` audience mapper. Request scope `openid`, use browser authorization, sign in with one fictional account, and choose **Use Token**. Clear the client session between roles, or use distinct browser profiles, to avoid reusing the previous role's login. Keep tokens local. [Postman OAuth 2.0](https://learning.postman.com/docs/use/send-requests/authorization/oauth-20/)

In **Bruno Desktop**, choose **Import → OpenAPI**, select the saved JSON file, and set the imported collection's origin to `http://127.0.0.1:5080`. Set the request's **Auth** type to **Bearer Token** and paste the current development access token obtained through the provider's PKCE flow. Use local secret variables if saving the collection. Switch to the Viewer token for deny cases. The OpenAPI import provides the request shapes and paths. [Bruno OpenAPI import](https://github.com/usebruno/bruno-docs/blob/main/v3/open-api/importOAS.mdx)

### PowerShell request examples

Use a fresh fictional SKU and store code if rerunning the creation sequence. All write examples target the disposable QA database. Enter the provider's short-lived access token at the masked prompt.

```powershell
$base = 'http://127.0.0.1:5080'
$adminToken = Read-Host -MaskInput 'Fictional Admin access token with MFA'
$headers = @{ Authorization = "Bearer $adminToken" }
$json = 'application/json'

Invoke-RestMethod "$base/api/v1/users/me" -Headers $headers
$storeBody = @{ code = 'QA-MANUAL'; name = 'Fictional Manual Store'; city = 'Tampa'; countryCode = 'US' } | ConvertTo-Json
$store = Invoke-RestMethod "$base/api/v1/stores" -Method Post -Headers $headers -ContentType $json -Body $storeBody
Invoke-RestMethod "$base/api/v1/stores?limit=1&sort=code" -Headers $headers
Invoke-RestMethod "$base/api/v1/stores/$($store.id)" -Headers $headers
Invoke-RestMethod "$base/api/v1/stores/$($store.id)" -Method Patch -Headers $headers -ContentType $json -Body '{"isActive":false}'
$duplicateStore = Invoke-WebRequest "$base/api/v1/stores" -Method Post -Headers $headers -ContentType $json -Body $storeBody -SkipHttpErrorCheck
$duplicateStore.StatusCode
$duplicateStore.Content

$productBody = @{ sku = 'QA-MUG'; name = 'Fictional QA Mug'; unitPrice = 12.50 } | ConvertTo-Json
$product = Invoke-RestMethod "$base/api/v1/products" -Method Post -Headers $headers -ContentType $json -Body $productBody
Invoke-RestMethod "$base/api/v1/products?search=mug&isActive=true&sort=-sku&limit=1" -Headers $headers
Invoke-RestMethod "$base/api/v1/products/$($product.id)" -Headers $headers
Invoke-RestMethod "$base/api/v1/products/$($product.id)" -Method Patch -Headers $headers -ContentType $json -Body '{"unitPrice":13.25,"isActive":false}'
(Invoke-WebRequest "$base/api/v1/products" -Method Post -Headers $headers -ContentType $json -Body $productBody -SkipHttpErrorCheck).StatusCode
(Invoke-WebRequest "$base/api/v1/products/not-a-uuid" -Headers $headers -SkipHttpErrorCheck).StatusCode
(Invoke-WebRequest "$base/api/v1/users/me" -SkipHttpErrorCheck).StatusCode

$viewerToken = Read-Host -MaskInput 'Fictional North Viewer access token'
$viewerHeaders = @{ Authorization = "Bearer $viewerToken" }
$north = (Invoke-RestMethod "$base/api/v1/stores?code=DEMO-NORTH" -Headers $headers).items[0]
$south = (Invoke-RestMethod "$base/api/v1/stores?code=DEMO-SOUTH" -Headers $headers).items[0]
Invoke-RestMethod "$base/api/v1/stores/$($north.id)/products" -Headers $viewerHeaders
(Invoke-WebRequest "$base/api/v1/stores/$($south.id)/products" -Headers $viewerHeaders -SkipHttpErrorCheck).StatusCode
(Invoke-WebRequest "$base/api/v1/products/$($product.id)" -Method Patch -Headers $viewerHeaders -ContentType $json -Body '{"isActive":true}' -SkipHttpErrorCheck).StatusCode
Remove-Variable adminToken,viewerToken,headers,viewerHeaders
```

Expected results are `201` for initial writes, `200` for valid reads and deactivations, `409` for duplicates, `404` for malformed route IDs, `401` for missing authentication, and `403` for the cross-store and Viewer modification attempts. With a disabled application account, valid provider authentication still results in `403` at the API. For failures, compare the `ProblemDetails` code and correlation ID with the response headers.
