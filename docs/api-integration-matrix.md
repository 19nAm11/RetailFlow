# RetailFlow HTTP integration tests

## Scope and regression checks

[ApiSurface.cs](../tests/RetailFlow.IntegrationTests/ApiSurface.cs) lists the 44 production method and path pairs. [HealthAndOpenApiTests](../tests/RetailFlow.IntegrationTests/HealthAndOpenApiTests.cs) compares them with the production endpoint registry, including each policy and request body declaration. It separately checks that local `/openapi/v1.json` lists the same operations, request body presence and primary success codes. A route addition, removal or verb change requires review.

- **Authentication** covers all 40 protected operations. Missing or invalid bearer credentials return `401` with a Bearer challenge. A disabled fixture account receives `403`. The [HTTP permission matrix](authorization.md#http-permission-tests) lists expected responses by identity, role and store scope.
- **Health** covers public `GET /health/live` and `GET /api/v1/health/live`, plus peer-restricted `GET /health/ready` and `GET /api/v1/health/ready`. Healthy responses expose only `status`. Readiness failures cover forbidden peers and unavailable dependencies.
- **Invitations** use `POST /api/v1/users/onboarding` with an external identity. [UserProvisioningTests](../tests/RetailFlow.IntegrationTests/UserProvisioningTests.cs) checks the single-field `200` response for `verifyEmail`, `completeProfile` and `pending`, rejected inputs, invite restrictions and `429 rate-limit-exceeded`.
- **Successful requests** use [independent JSON expectations](../tests/RetailFlow.IntegrationTests/WireDto.cs) for exact field names, nested DTOs, nullability, IDs, UTC timestamps and decimal USD amounts on seeded responses. [Live requests](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.SuccessContracts.cs) follow creation locations, check replay headers and verify empty `204` responses. Created timestamps are compared at PostgreSQL microsecond precision.
- **Pagination** walks all nine cursor collections with `limit=1`, compares each row in order with a seeded single-page read at `limit=100`, and requires a final null cursor. Invalid cursors, limits outside 1–100, repeated limits and unknown options are rejected.
- **Rejected requests** exercise [all ten JSON operations](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.ErrorContracts.cs) with truncated JSON, duplicate properties, unknown fields and unsupported media types. Bodyless business routes reject unexpected bodies. Other cases include `405` with `Allow`, duplicate identities, SKUs and store codes, missing resources, invalid quantities and unsupported analytics parameters. Rejected writes are checked against persisted state.
- **Common headers and errors** use [HttpContract](../tests/RetailFlow.IntegrationTests/HttpContract.cs) to check media type, no-store and correlation UUIDs, plus Problem Details status, code, type, title, detail, instance and the structure of field errors when present.

When changing a route, update the operation list and supply live success and rejection cases. Exact response fields deliberately flag additions for review. These are in-process HTTP samples. They do not establish full schema compatibility with every client or test reverse-proxy behavior.

## Request validation audit

The [route inventory](../tests/RetailFlow.IntegrationTests/ApiSurface.cs) contains ten JSON operations, fourteen filtered GETs, sixteen other protected operations and four health routes. [Shared HTTP conventions](../src/RetailFlow.Api/Http/ApiHttpDefaults.cs) enforce the 64 KiB body cap, strict JSON, duplicate parameter rejection and bodyless routes. Protected handlers without declared query inputs reject unexpected options after authorization. Filtered handlers validate their own allowlists. Malformed path IDs keep their routing behavior. A valid but inaccessible scope still goes through authorization.

The stock detail, order detail, history and closure routes marked `IgnoredStoreHint` tolerate a single valid `storeId` hint for compatibility. [Store access tests](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.cs) check the stock returned belongs to the authorized route store. [Order isolation tests](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.OrderStoreIsolation.cs) require the same hidden-order response and unchanged stock even when a hint names an accessible store.

| Input group | Server checks | Regression evidence |
| --- | --- | --- |
| Provision and update membership | Configured issuer, bounded subject, up to 100 distinct store grants, required IDs and supported role. Onboarding has no client-supplied profile or role body. | [Provisioning](../tests/RetailFlow.IntegrationTests/UserProvisioningTests.cs) |
| Store create and patch | Required code, name, city and country on create. Canonical code and bounded text. PATCH needs an editable field and distinguishes absent values from nullable region. | [Store lifecycle](../tests/RetailFlow.IntegrationTests/StoreLifecycleTests.cs) |
| Product create and patch | Required SKU, name and exact decimal price on create. Whole cents and range checked after lossless binding. Nullable description can be cleared. | [Product API](../tests/RetailFlow.IntegrationTests/ProductApiTests.cs) |
| Adjust stock and set reorder threshold | Required store, product and adjustment fields, signed nonzero correction or positive receipt, kind-specific reason limits, nonnegative threshold and 32-bit bounds | [Inventory errors](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.InventoryErrors.cs) |
| Create order and summarize orders | One 1–128 character idempotency key for creation, 1–50 unique lines with positive units. Summary needs 1–100 distinct stores and an ordered UTC window. | [Order HTTP contract](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.OrderHttpContract.cs) |
| Nine cursor collections | Users, stores, products, store catalog, stock, movements, low stock, replenishment and orders check page size, filters and bound cursor. Order and movement filters use the same UTC parser. | [Pagination matrix](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.SuccessContracts.cs) |
| Five analytics GETs | Distinct store IDs for operations, sales, top products and daily charts. Sales windows use timestamps, top products adds a bounded limit, and daily dates must span 1–366 days. | [Request boundary cases](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.RequestValidation.cs) |

The [JSON matrix](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.ErrorContracts.cs) sends missing bodies and omits or nulls each required field of a minimal valid payload on all ten JSON routes. PATCH fixtures contain one editable field. The tests compare persisted administration, inventory and order state before and after rejected requests. Additional cases cover nested values, oversized arrays, monetary underflow, timestamp precision, invalid dates, identifiers and query syntax. [Shared response assertions](../tests/RetailFlow.IntegrationTests/HttpContract.cs) require nonempty field errors for HTTP 400 alongside the standard Problem Details fields.

## Accounts, catalog and store scope

The live route matrix exercises the real ASP.NET Core endpoints with signed fixture access tokens and PostgreSQL. In the role columns, **Store member** covers Manager, Associate, and Viewer accounts assigned to the requested store. **Account only** covers an unassigned account and a global Admin session without MFA or a store assignment.

| Method and path under `/api/v1` | Admin with MFA | Store member | Account only | Additional coverage |
| --- | --- | --- | --- | --- |
| `GET /users/me` | `200` | `200` | `200` | Safe profile fields, exact issuer and subject, expired MFA, revoked and suspended grants |
| `GET /stores` | `200` | `200` within scope | `200` empty | Exact code filter, empty and maximum pages, stable order, cursor scope and tampering |
| `POST /stores` | `201` | `403` | `403` | Normalized duplicate codes racing, field validation, resource location |
| `GET /stores/{storeId}` | `200` | `200` within scope | `403` | Other-store denial, malformed IDs, missing IDs with and without global access |
| `PATCH /stores/{storeId}` | `200` | `403` | `403` | Invalid, empty, and immutable fields, missing store, stale writes, deactivation and restoration |
| `GET /stores/{storeId}/products` | `200` | `200` within scope | `403` | USD unit price, status, SKU and name search, sorting, empty results, store-bound cursors |
| `GET /stores/{storeId}/products/{productId}` | `200` | `200` within scope | `403` | Other-store denial and unknown product |
| `GET /stores/{storeId}/inventory` | `200` | `200` within scope | `403` | Store-only balances, current product summaries, literal SKU/name search, bounded SQL projection, stable pagination, cursor scope, and disabled-store access |
| `GET /stores/{storeId}/inventory/{productId}` | `200` | `200` within scope | `403` | Store-isolated balances, zero balance for a known SKU without stock, unknown product |
| `GET /inventory/{storeId}/{productId}` | `200` | `200` within scope | `403` | Recorded zero versus missing balance, identical legacy response, invalid IDs, and cross-store denial |
| `GET /stores/{storeId}/orders/{orderId}` | `200` | `200` within scope | `403` | Other-store denial, cross-store child ID under an authorized store, missing order, historical prices |
| `POST /analytics/orders/summary` | `200` | `200` within scope | `403` | Mixed-store denial, aggregate boundaries, duplicate and empty IDs, explicit UTC and valid ranges |
| `GET /products` | `200` | `403` | `403` | Active filter, case-insensitive and literal search, parameterized SQL projection, ordering and pagination |
| `POST /products` | `201` | `403` | `403` | Concurrent normalized SKUs, price and text validation, optional fields, detail location |
| `GET /products/{productId}` | `200` | `403` | `403` | Active and inactive records, nullable description, timestamps, missing and malformed IDs |
| `PATCH /products/{productId}` | `200` | `403` | `403` | Immutable fields, malformed values, stale updates, reactivation and reservation history |
| `GET /admin/users` | `200` | `403` | `403` | Enabled filter, stable same-time ordering, maximum page, cursor reuse and payload minimization |
| `POST /admin/users` | `201` | `403` | `403` | Invalid issuer, missing store, duplicate identity races, atomic membership and audit writes |
| `GET /admin/users/{userId}` | `200` | `403` | `403` | Provisioned user location, missing and malformed user IDs |
| `GET /admin/users/{userId}/store-memberships/{storeId}` | `200` | `403` | `403` | Unknown and revoked grants, malformed and missing stores |
| `PUT /admin/users/{userId}/store-memberships/{storeId}` | `201` or `200` for another account, `403` for self-assignment | `403` | `403` | Invalid roles and properties, missing store, concurrent first grant, reactivation, effective permissions |
| `DELETE /admin/users/{userId}/store-memberships/{storeId}` | `204` | `403` | `403` | Missing user, repeat revoke, audit count and immediate effect on the same token |

Every row also exercises anonymous `401`, unknown and disabled local accounts `403`, and the correlation ID on authorization errors. The store ownership tests distinguish `403` for an inaccessible parent from `404` for a child missing within an accessible parent. Token validation tests exercise signature, issuer, audience, expiry, and related claims. `OrderWrite` is also exercised through policy probes.

## Inventory adjustments and audit history

| Method and path under `/api/v1` | Coverage |
| --- | --- |
| `POST /inventory/adjustments` with `kind: receipt` | Manager assignment, anonymous and forbidden requests, cross-store and disabled-store denial, missing product, field validation, concurrent first receipts, quantity overflow, and PostgreSQL commit failure rollback |
| `POST /inventory/adjustments` with `kind: correction` | Positive and negative deltas, required reason codes, before and after audit values, cross-store and disabled-store denial, zero available after a valid reduction, below-reserved and negative balance rejection, concurrent reductions, and rollback of an existing balance on commit failure |
| `GET /stores/{storeId}/inventory-movements/{movementId}` | Adjustment location returns the committed movement, wrong store returns `404`, and a Viewer receives `403` |
| `GET /inventory/movements` | Store, product, order ID, type, and time filters, deactivated product history, safe actor details, original correlation ID, stable ordering across timestamp ties, cursor scope, and store audit permissions |
| `PATCH /inventory/{storeId}/{productId}/reorder-threshold` | Manager and active-store requirements, cross-store denial, missing balances, invalid thresholds, updates to a balance with a reservation, and recovery after a lost commit acknowledgment or explicit PostgreSQL rollback |
| `GET /inventory/low-stock` | Inclusive boundary, zero thresholds, reservation-driven availability, recorded balances and inactive products, filtering, pagination, and store scope |
| `GET /inventory/replenishment` | Store filtering, cursor isolation, physical and reserved shortfalls, suggested quantity and zero thresholds |

Inventory error contract tests cover the Problem Details media type, stable `code` and `type`, correlation header and `instance`, authorization before other scoped validation, malformed JSON and request limits, scoped missing resources, insufficient stock, and rollback of stale balance writes.

The [PostgreSQL stock audit checks](testing-strategy.md#postgresql-stock-audit-checks) reconcile balances with pending order lines and check each movement before and after receipts, corrections and order transitions. They include a forced rollback on the second expiry release and simultaneous corrections against reserved stock.

The adjustment audit test races a receipt and positive and negative corrections against a stock rejection and a deferred PostgreSQL commit failure. It matches each successful response to one movement and outbox event, reconciles the movement snapshots to the final balance, and verifies the same history through the paginated API. Separate tests verify that both adjustment kinds retain a single movement after an automatic retry and that legacy rows keep their original snapshots. [Reconciliation and historical limits](database.md#reconciling-physical-stock-adjustments)

The inventory read review compares SQL query counts for one-item and 100-item balance, low-stock, and movement pages. It follows each full-page cursor, measures the serialized response with maximum-length fields, and verifies that the same token and cursors receive `403` after membership revocation.

## Orders

| Method and path under `/api/v1` | Success and failure coverage |
| --- | --- |
| `POST /orders` | `201` after commit, `Location`, server-priced USD snapshots, 50-item cart and 128-character key. Equivalent and concurrent duplicates replay with `200`. Changed payloads and insufficient stock return `409`. Invalid carts, idempotency keys, inactive or unknown products, and totals above the supported range return `400`. Forbidden and inactive stores return `403`. Oversized requests return `413`. Unsupported content types return `415`. |
| `GET /orders` | Store and status filters, UTC date boundaries, stable cursor pagination, empty results, invalid filters and cursors (`400`), and out-of-scope store filters (`403`). |
| `GET /orders/{id}` | Lifecycle states, immutable prices and quantities, missing IDs, and concealed cross-store orders (`404`). |
| `GET /stores/{storeId}/orders/{orderId}` | The create response location, matching detail JSON, inaccessible parent (`403`), and missing or cross-store child within an authorized parent (`404`). |
| `GET /orders/{id}/events` | Exact event and actor fields, committed sequence order including timestamp ties, original correlation IDs, current store-read permissions, and independence from outbox publication. Missing and concealed orders return `404`. |
| `POST /orders/{id}/confirm` | Reserved stock consumption and an updated order (`200`), same-action replay after the deadline (`200`), invalid bodies (`400`), missing or concealed orders (`404`), and conflicting terminal states, overdue orders, and inconsistent reservations (`409`). |
| `POST /orders/{id}/cancel` | Reserved stock release and an updated order (`200`), same-action replay after the deadline (`200`), invalid bodies (`400`), missing or concealed orders (`404`), and conflicting terminal states, overdue orders, and inconsistent reservations (`409`). |
| `POST /analytics/orders/summary` | Committed state counts, UTC range boundaries, invalid store/date inputs (`400`), and mixed authorized/unauthorized stores (`403`). |

The same matrix exercises missing and invalid tokens (`401`) and unknown or disabled application accounts (`403`) on every row. Negative cases verify the ProblemDetails media type, stable code and type, status, correlation ID, and cache policy. Live create tests send raw malformed JSON, duplicate or server-owned fields, wrong field types, and invalid media and body sizes through the production endpoint.

The lifecycle test compares detail, scoped detail, status-filtered lists, event history, and reporting after confirmation, cancellation, and expiration. Expiration runs through the production expiry command against PostgreSQL with a controlled database clock. Snapshot comparisons verify that rejected requests and replays leave orders, items, inventory, reservations, movements, history, outbox, and idempotency records unchanged. Multi-item tests also force failures on later cart items and at intermediate transaction stages to verify rollback.

The [terminal race matrix](order-closure-concurrency.md#five-terminal-races) exercises conflicting actions, duplicate confirmations, duplicate cancellations and each action against expiry. Two successful responses to the same action must agree on the order and closure time. Every race must leave one terminal history entry, one terminal outbox event and one terminal movement per SKU.

### Order creation idempotency and recovery

The [order contract](api-contract.md#idempotency-and-correlation-headers) binds a successful create to its authenticated actor and case-sensitive key. The [HTTP tests](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.OrderIdempotency.cs) submit two lines for two and three units. Each SKU starts with ten on hand.

| Request or failure | Required HTTP result | PostgreSQL evidence |
| --- | --- | --- |
| No key | `400 invalid-idempotency-key` with an `idempotencyKey` field error | No claim or business writes |
| First valid submission | `201` and `Idempotency-Replayed: false` | One completed binding with original status 201 and order ID |
| Identical body or reversed line order | `200` and `Idempotency-Replayed: true` | Original order and expiry, no additional holds or events |
| Different quantity, product or authorized store with the same actor and key | `409 idempotency-conflict` | Original binding remains usable, including after a same-price product substitution |
| Ten simultaneous identical submissions | One `201` and nine `200` responses sharing the same order and location | Nine waiters block on the claim while the first transaction holds the key |
| First claimant fails while duplicates wait | Stock rejection or injected server failure for the first request, one successful creator among the waiters | Failed work rolls back, the winning request binds the key once |
| HTTP disconnect with a processing claim | Client receives no status. Retry after host restart returns `201` | Staged order, claim, holds, movements and outbox row roll back together |
| HTTP disconnect after commit | Client receives no status. Retry after host restart returns `200` | The completed binding and full committed snapshot remain unchanged |
| Replay after a terminal action | `200` with the current authorized order status | [Order history](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.OrderEventHistory.cs) and stock remain unchanged |

Successful responses must contain the original scoped `Location`. Each attempt has its own correlation ID. Errors omit both location and replay headers. The tests verify one order, one completed key, one history entry, one outbox event, two reservation links and two reserve movements. The resulting balances are ten on hand with two and three reserved respectively.

[Disconnect tests](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.OrderDisconnect.cs) use Kestrel on an ephemeral loopback port. EF interceptors pause a request either while its claim is still processing or immediately after the transaction commits. The HTTP client cancels the request and the test waits for server-side cancellation. A separate database connection checks visibility. A fresh API host then uses the same PostgreSQL database, identity, key and cart. These tests cover controlled client disconnects and host restarts. They do not simulate an operating-system crash or proxy retries. [Persistence tests](../tests/RetailFlow.IntegrationTests/IdempotencyPersistenceTests.cs) separately verify that PostgreSQL prevents a processing claim from committing.

Run the focused cases with Docker available and `RETAILFLOW_TEST_POSTGRES` unset.

```powershell
dotnet test tests/RetailFlow.IntegrationTests -c Release --filter 'FullyQualifiedName~SameOrderKeyRecoversAcrossHttpDisconnect|FullyQualifiedName~SameKeyReplaysIdenticalBody|FullyQualifiedName~TenByteIdentical|FullyQualifiedName~TenConcurrentOrdersWithTheSameKey|FullyQualifiedName~CreateOrderReturnsCommittedDetails|FullyQualifiedName~OrderKeyBelongsToTheCaller|FullyQualifiedName~CreateOrderValidatesTheLiveRequest|FullyQualifiedName~OrderCreationRecoversAnUncertainCommit|FullyQualifiedName~PostgreSqlRejectsCommittingAnIncompleteClaim'
```

## Analytics reads

| Method and path under `/api/v1` | Coverage |
| --- | --- |
| `GET /analytics/sales` | Confirmed totals and counts in a UTC confirmation window |
| `GET /analytics/top-products` | Confirmed quantities and historical revenue, bounded limits and deterministic ties |
| `GET /analytics/daily-orders` | UTC creation dates and current order status counts |
| `GET /analytics/daily-sales` | UTC confirmation dates, sales, order counts and empty dates |
| `GET /analytics/operations` | Active reservations, low-stock row fields and overflow flag |

All five reads check a valid store selection, an unknown option and repeated `storeIds` parameters.

## Verification

Run the live matrix and its supporting suites with the default Testcontainers PostgreSQL fixture. Each database test creates and migrates a disposable database. The fixture also accepts a disposable PostgreSQL server through `RETAILFLOW_TEST_POSTGRES`. [PostgreSQL test setup](ef-core.md#postgresql-tests)

```powershell
dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj --filter 'FullyQualifiedName~HealthAndOpenApiTests|FullyQualifiedName~AccessPolicyTests|FullyQualifiedName~UserProvisioningTests|FullyQualifiedName~JwtAuthenticationTests|FullyQualifiedName~StoreReadApiTests|FullyQualifiedName~StoreCreationTests|FullyQualifiedName~StoreLifecycleTests|FullyQualifiedName~ProductApiTests'
```

Run the full integration suite to include hosted expiration, deadline races, and high-contention reservation tests alongside the HTTP matrix.

```powershell
dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj -c Release
```

## Remaining requirements

The JWT integration still needs a deployment strategy for provider-side revocation of unexpired tokens. RetailFlow account disablement and store membership revocation are checked on each request today.
