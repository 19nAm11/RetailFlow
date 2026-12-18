# RetailFlow HTTP integration tests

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
| `PUT /admin/users/{userId}/store-memberships/{storeId}` | `201` or `200` | `403` | `403` | Invalid roles and properties, missing store, concurrent first grant, reactivation, effective permissions |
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

Inventory error contract tests cover the Problem Details media type, stable `code` and `type`, correlation header and `instance`, authorization before other scoped validation, malformed JSON and request limits, scoped missing resources, insufficient stock, and rollback of stale balance writes.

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

## Verification

Run the live matrix and its supporting suites with the default Testcontainers PostgreSQL fixture. Each database test creates and migrates a disposable database. The fixture also accepts a disposable PostgreSQL server through `RETAILFLOW_TEST_POSTGRES`. [PostgreSQL test setup](ef-core.md#postgresql-tests)

```powershell
dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj --filter 'FullyQualifiedName~AccessPolicyTests|FullyQualifiedName~UserProvisioningTests|FullyQualifiedName~JwtAuthenticationTests|FullyQualifiedName~StoreReadApiTests|FullyQualifiedName~StoreCreationTests|FullyQualifiedName~StoreLifecycleTests|FullyQualifiedName~ProductApiTests'
```

Run the full integration suite to include hosted expiration, deadline races, and high-contention reservation tests alongside the HTTP matrix.

```powershell
dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj -c Release
```

## Remaining requirements

The JWT integration still needs a deployment strategy for provider-side revocation of unexpired tokens. RetailFlow account disablement and store membership revocation are checked on each request today.
