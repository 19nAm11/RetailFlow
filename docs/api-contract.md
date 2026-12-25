# RetailFlow REST API v1.0

All paths in the endpoint tables are relative to `/api/v1`. The tables describe the live API and mark planned routes. The [integration matrix](api-integration-matrix.md) maps each live store, catalog, identity, and access route to its tests. The contract follows the [requirements](requirements.md), [business rules](business-rules.md), [database design](database.md), and [threat model](threat-model.md).

## Transport and data conventions

- Every operation can return `429 rate-limit-exceeded` with `Retry-After` in seconds. Wait before retrying and keep the original order idempotency key. See [request limits, authentication and replica behavior](api-request-limits.md).
- Use HTTPS. Successful responses with bodies use `application/json`. Requests with JSON bodies use `Content-Type: application/json`. API errors use `application/problem+json`. A `204` response has no body.
- JSON property names are case-sensitive camelCase. Body and query identifiers use nonempty, hyphenated UUID strings (8-4-4-4-12). Query IDs cannot have surrounding whitespace. Quantities are JSON integers within signed 32-bit storage limits and any narrower endpoint bounds.
- Timestamp filters and summary windows require UTC, seconds and either `Z` or a numeric zero offset. An optional decimal point must be followed by one to six digits. Use `2026-01-01T12:00:00.123456Z` or encode the plus in `+00:00` as `%2B` in query strings. Supplied windows require start < end and exclude the end. Daily chart endpoints use UTC calendar dates instead.
- Business endpoints accept only the documented query options. Omit the query string for operations without filters. Supply each option once. Boolean filters accept `true` or `false` case-insensitively. Use one to three ASCII digits for `limit`, with a value from 1 through 100. A sign, whitespace or additional padding beyond three digits is invalid.
- For compatibility, both stock detail paths, both order detail paths, order event history, confirmation and cancellation tolerate one well-formed `storeId` query hint. It never selects the store or grants access. The route or persisted order determines the scope. Malformed hints and extra parameters are invalid.
- Schema fields are required unless marked optional. A nullable response field is present with a `null` value where appropriate. Reject unknown request properties, invalid enum values, and duplicate singleton parameters. Clients should tolerate new response fields.
- The API limits request bodies to 64 KiB. Order and list endpoints use the contract bounds of 50 order lines and 100 results per page. APIs that accept controlled text validate lengths after trimming. Canonicalize SKU and store code inputs by trimming and uppercasing. Preserve opaque credentials and idempotency keys as issued.
- Protected responses use `Cache-Control: no-store`. Route scope and the authenticated actor determine ownership. Requests never supply server-managed balances, actor IDs for stock/order actions, order status, or deadlines as writable fields.

## Authentication and authorization

Send all requests over HTTPS. Only Development loopback permits HTTP. Other plaintext requests return `400 https-required` without redirection. Browser access from a separate origin requires an explicit HTTPS allowlist entry. [CORS, transport and security headers](http-security.md)

Use `Authorization: Bearer <access-token>` on protected requests. The React client signs in with an OpenID Connect provider using Authorization Code with PKCE and sends an API-audience access token. Keep tokens out of URLs, persistent browser storage, and logs. The API validates the issuer, audience, signature, and lifetime. Local account disablement and membership revocation take effect on the next request, even with the same token. Provider-side revocation of a still-valid JWT requires deployment integration. Sign-in, token issuance, and sign-out use provider flows. Deployed Admin access requires MFA enforced by the identity policy. [RetailFlow OIDC setup](oidc-authentication.md) · [Bearer token usage](https://www.rfc-editor.org/rfc/rfc6750.html) · [OAuth security guidance](https://www.rfc-editor.org/rfc/rfc9700.html)

The API resolves the enabled account and current grants from authoritative access state on each protected request, including retries. Scoped endpoints validate the role and requested store before looking up a child resource. Look up orders and movements within the authorized store, rather than loading by ID and returning another store's data. Denials disclose no protected fields, counts, or status. Role and assignment changes take effect on the next protected request.

Local access is resolved from the exact verified `(iss, sub)` pair. RetailFlow stores the account, global Admin grant, and store assignments. The authentication layer supplies the verified pair and Admin MFA result to `ApplicationAccessResolver`. A disabled account has no protected access. [OpenID Connect identity claims](https://openid.net/specs/openid-connect-core-1_0.html#ClaimStability)

| Policy | Required grant |
| --- | --- |
| `Authenticated` | Valid credential and an enabled RetailFlow account. A valid identity without an enabled account has no protected access. |
| `StoreRead` | Viewer, Associate, or Manager assignment for the requested store, or Admin. Store discovery returns only accessible stores. |
| `OrderWrite` | Associate or Manager assignment for the requested store. Admin requires an explicit staff assignment to use this policy. |
| `InventoryWrite` | Manager assignment for the requested store. Admin requires an explicit manager assignment to use this policy. |
| `InventoryAuditRead` | Manager assignment for the requested store, or Admin. |
| `AdminOnly` | Global Admin grant with the deployed MFA policy satisfied. |
| `OperationsOnly` | Restricted operational network access. This policy does not rely on a staff token. |

Disabling a store suspends its membership grants, including assignments held by Admins. An enabled Admin with MFA assurance retains historical inventory, order, and audit reads at the disabled store. Order and inventory writes require an active store. Global access administration remains available to the Admin. Re-enabling a store restores grants for enabled users whose memberships are still unrevoked. Disabled stores stay hidden from staff and Viewer store discovery based on membership.

The [permissions matrix](authorization.md#permissions-matrix) maps Admin, Staff Manager, Staff Associate, and Viewer to operational and reporting policies.

## Endpoints

Protected operations can return `401`, `403`, or `500` in addition to the endpoint-specific statuses below. An invalid query or request body uses `400`. A malformed UUID in a path fails route matching and returns `404`. A scoped request denied by its store policy returns `403` before child lookup, including well-formed store IDs outside the caller's accessible set. For a caller allowed to access the store, an unknown child ID or an ID belonging to a different store returns the same `404`.

### Session context, stores, and inventory

| Method and path | Policy | Request and success response | Additional outcomes |
| --- | --- | --- | --- |
| `POST /users/onboarding` | `ExternalIdentity` | No query or body. Opt-in [provider invitation](checkpoint-i-plus/registration-design.md). `200` with `status` equal to `verifyEmail`, `completeProfile` or `pending`. | `400` supplied input, `401` invalid credentials, `403` disabled, ineligible, already approved or feature off, `429` subject limit exceeded. |
| `GET /users/me` | `Authenticated` | No body. `200 AccountContext` with current grants and `Cache-Control: no-store`. | `401` without a valid credential. `403` for a valid identity with an unknown, pending or disabled account. |
| `GET /stores` | `Authenticated` | `200 Page<Store>` limited to visible stores. Filters and order below. | `400` invalid query parameters or cursor. An account with no visible stores receives an empty page. |
| `POST /stores` | `AdminOnly` | `CreateStoreRequest`. `201 StoreWriteResponse`. `Location` points to the new store detail route. | `400` validation, `401` missing or invalid credential, `403` missing Admin grant or MFA, `409 store-code-conflict`, `413` body limit, `415` content type. |
| `GET /stores/{storeId}` | `Authenticated` with store visibility check | `200 Store`. | `404` for an MFA-authorized Admin requesting a missing store. `403` for other accounts when the store is outside their visible directory. |
| `PATCH /stores/{storeId}` | `AdminOnly` | `UpdateStoreRequest`. `200 StoreWriteResponse`. | `400` validation, `401` missing or invalid credential, `403` missing Admin grant or MFA, `404` missing store, `409 store-update-conflict`, `413` body limit, `415` content type. |
| `GET /stores/{storeId}/products` | `StoreRead` | `200 Page<ProductListItem>` for the shared catalog under an authorized store context. | `400` invalid query or cursor, `403` unavailable store. |
| `GET /stores/{storeId}/products/{productId}` | `StoreRead` | `200 Product`. | `403` unavailable store, `404` unknown product. |
| `GET /stores/{storeId}/inventory` | `StoreRead` | `200 Page<InventoryListItem>`. Lists stored balances with product summaries. | `400` invalid query or cursor, `403` unavailable store. |
| `GET /inventory/low-stock` | `StoreRead` | `200 Page<InventoryListItem>` for one store selected by `storeId`. | `400` invalid query or cursor, `401` missing or invalid credentials, `403` unavailable store. |
| `GET /inventory/replenishment` | `StoreRead` | `200` with paged replenishment items for one store selected by `storeId`. | `400` invalid query or cursor, `401` missing or invalid credentials, `403` unavailable store. |
| `GET /inventory/{storeId}/{productId}` | `StoreRead` | `200 InventoryBalance`. See the balance lookup outcomes below. | `401` missing or invalid credentials, `403` unavailable store, `404` unknown product or malformed route ID. |
| `GET /stores/{storeId}/inventory/{productId}` | `StoreRead` | Same balance lookup and response as `GET /inventory/{storeId}/{productId}`. | Same errors. |
| `PATCH /inventory/{storeId}/{productId}/reorder-threshold` | `InventoryWrite` | `ReorderThresholdRequest`. `204` after setting the threshold. | `400` invalid body, `401` missing or invalid credentials, `403` unavailable store or insufficient permission, `404` missing balance, `409 inventory-update-conflict`, `413` body limit, `415` content type. |
| `POST /inventory/adjustments` | `InventoryWrite` | `ReceiptRequest` or `CorrectionRequest`. `201 InventoryMovement`. `Location` points to the corresponding movement route. | `400` validation, `401` missing or invalid credentials, `403` unavailable store or insufficient permission, `404` unknown product, `409` stock, range, or update conflict, `413` body limit, `415` content type. |
| `GET /inventory/movements` | `InventoryAuditRead` | `200 Page<InventoryMovement>` for the store selected by `storeId`. | `400` invalid query or cursor, `401` missing or invalid credentials, `403` unavailable store or insufficient audit permission. |
| `GET /stores/{storeId}/inventory-movements/{movementId}` | `InventoryAuditRead` | `200 InventoryMovement`. | `403` inaccessible store, `404` missing movement in the requested store. |

The staff API exposes store and product read models. Store catalog reads include active and inactive products across the shared catalog and use the route store solely to authorize access. Admins can provision and edit stores through the store endpoints.

The inventory list includes recorded balances for active and inactive products, including balances with zero on hand. A product without a balance at the requested store is absent from the list. An authorized store with no matching balances returns `200` with empty `items` and a null `nextCursor`. Quantities reflect the selected store. The product name, unit price, currency, and active status reflect the current catalog.

#### Inventory balance lookup

An inventory balance lookup is read-only and uses the `storeId` and `productId` from the path. For a known catalog product, the response includes `storeId`, `productId`, `sku`, `onHand`, `reserved`, `available`, `updatedAt`, `reorderThreshold`, and `isLowStock`.

| Condition | Response |
| --- | --- |
| A balance exists at the requested store | `200` with recorded `onHand` and `reserved`, `available = onHand - reserved`, and the last update in UTC. The timestamp is present even when all quantities are zero. |
| The product exists without a balance at the requested store | `200` with all three quantities set to zero, `updatedAt: null`, `reorderThreshold: null`, and `isLowStock: false`. Balances at other stores have no effect. |
| The caller can read the store and the product ID is unknown or the empty UUID | `404 not-found`. |
| Either path ID is malformed | `404 not-found`. |
| The caller cannot read the store, or the store ID is unknown or the empty UUID | `403 forbidden` for authenticated requests. Store access is checked before the product lookup. |

#### Reorder thresholds and low stock

A recorded balance is low on stock when `onHand - reserved <= reorderThreshold`. The threshold defaults to zero, which matches a balance with zero available units. Active and inactive products with recorded balances are eligible. Reservations can make a balance low on stock while its on-hand quantity stays the same.

Use `PATCH /inventory/{storeId}/{productId}/reorder-threshold` with `{"reorderThreshold": 5}` to change an existing balance. A Manager assignment at the active store is required. The update changes the threshold and update timestamp. Resubmitting the current value returns `204` and preserves the timestamp. The response to a missing balance is `404`, including for a catalog product whose inventory has yet to be initialized at the store.

If the server loses the threshold commit acknowledgment, it checks the current value under the balance lock. A matching value returns `204`. A different value returns `409 inventory-update-conflict` and preserves the current threshold. Refresh the balance before submitting another change.

`GET /inventory/low-stock` requires a `storeId`. Optional `productId`, `sku`, and `search` filters combine with the low-stock condition. The list uses the same sorting and page limits as the store inventory list. A cursor is valid for the caller, store, endpoint, and filters from the page that returned it. An authorized store with no matching balances returns empty `items` and a null `nextCursor`.

#### Replenishment summary

`GET /inventory/replenishment` lists recorded balances with `available < reorderThreshold`. Use the low-stock list's store, product, search, sort, and page parameters. The response includes `items` and `nextCursor`. Each item includes `storeId`, `productId`, `sku`, `name`, `isActive`, `onHand`, `reserved`, `available`, `reorderThreshold`, and the quantities below.

| Field | Formula |
| --- | --- |
| `available` | `onHand - reserved` |
| `availableShortfall` | `max(0, reorderThreshold - available)` |
| `physicalShortfall` | `max(0, reorderThreshold - onHand)` |
| `reservationShortfall` | `availableShortfall - physicalShortfall` |
| `suggestedReplenishment` | `physicalShortfall` |

For example, with 3 on hand, 2 reserved, and a threshold of 5, availability is 1 and the available shortfall is 4. The physical and reservation shortfalls are 2 each, so the suggested replenishment is 2. With 10 on hand, 8 reserved, and the same threshold, the available shortfall is 3, all of it due to reservations. Suggested replenishment is zero. The rule targets the current physical gap to the threshold. Confirmations and releases can change the next result.

#### Inventory adjustments

Receipts and corrections require a Manager assignment at the active `storeId` in the request body. The first receipt or positive correction initializes the store/product balance. Both operations preserve `reserved`. A correction can reduce `onHand` to exactly `reserved`. Successful writes commit the balance, movement, and outbox event together. The movement contains `before` and `after` snapshots and records the correction's `reasonCode` in its `reason` field.

#### Inventory movement history

`GET /inventory/movements` requires one `storeId` per request. Managers can read history for assigned active stores. Admins with MFA can read any existing store, including disabled stores. History includes movements for deactivated products. An authorized query with no matching movements returns empty `items` and a null `nextCursor`.

Use optional `productId`, `orderId`, and `kind` filters together with `occurredFrom` (inclusive) or `occurredBefore` (exclusive). Use UTC timestamps with seconds and up to six fractional digits. If both bounds are supplied, `occurredBefore` must be later than `occurredFrom`. `kind=cancel` selects user-initiated releases and `kind=expire` selects worker-initiated releases. Pages default to 25 movements and accept up to 100. Sort by `occurredAt` or `-occurredAt` (default) with the movement ID in the same direction to break ties.

#### Inventory errors

Inventory errors use Problem Details. The `correlationId` matches `X-Correlation-ID` and appears in `instance` as `urn:uuid:{correlationId}`. For requests with a bindable body or query and a valid store selector, the API checks the caller's store permissions before validating other operation fields or looking up products. Authorized list filters with no matches return an empty page.

| HTTP status and code | Meaning |
| --- | --- |
| `400 validation-failed` | Invalid input or malformed JSON. Field-level validation includes `errors` when field paths are available. |
| `400 invalid-cursor` | The cursor is invalid, expired, or belongs to a different actor, store, route, or set of query options. |
| `401 authentication-required` | Valid credentials are required. |
| `403 forbidden` | The selected store is outside the caller's authorized scope or the caller lacks the required permission. An unknown store uses the same response. |
| `404 not-found` | A product, balance required for a threshold update, or movement could not be found within the authorized scope, or the route did not match. A known product without a balance still returns `200` on a stock detail lookup. |
| `409 insufficient-stock` | A reduction exceeds the available quantity evaluated against the locked balance. Refresh the balance and reconsider the reduction. |
| `409 inventory-balance-conflict` | An adjustment would exceed `2,147,483,647` units on hand. |
| `409 inventory-update-conflict` | The database detected a stale balance during an adjustment or threshold write, or the threshold differs from the requested value after an uncertain commit. Refresh the balance before retrying. |

#### Store writes

Store creation trims text fields and uppercases `code` and `countryCode`. A blank or omitted `region` is stored as `null`. The server assigns the ID and UTC timestamps and creates the store as active. Store codes are unique across active and inactive stores, so equivalent concurrent submissions produce one creation and one `409`. A successful write logs the store ID, canonical code, and acting user ID in the request's correlation scope.

Store PATCH updates only supplied fields in one write. Use `region: null` to clear the region. The store ID, code, and creation timestamp are immutable. Repeating the same effective update preserves `updatedAt`. A concurrent change returns `409` and leaves the newer state intact. Changing `isActive` applies the [store lifecycle rules](business-rules.md#store-lifecycle).

### Product administration

| Method and path | Policy | Request and success response | Additional outcomes |
| --- | --- | --- | --- |
| `GET /products` | `AdminOnly` | `200 Page<ProductListItem>`. Search, status, sorting, and cursor options below. | `400` invalid query parameters or cursor. No matches return an empty page. |
| `POST /products` | `AdminOnly` | `CreateProductRequest`. `201 ProductResponse` with `Location` pointing to `/api/v1/products/{productId}`. | `400` invalid body, `401` missing or invalid credential, `403` missing Admin grant or MFA, `409 product-sku-conflict`, `413` body limit, `415` content type. |
| `GET /products/{productId}` | `AdminOnly` | `200 ProductResponse` for an active or inactive catalog product. | `401` missing or invalid credential, `403` missing Admin grant or MFA, `404` unknown product UUID. |
| `PATCH /products/{productId}` | `AdminOnly` | `UpdateProductRequest`. `200 ProductResponse`. | `400` invalid body, `401` missing or invalid credential, `403` missing Admin grant or MFA, `404` unknown product UUID, `409 product-update-conflict`, `413` body limit, `415` content type. |

Product creation assigns a UUID, fixed currency `USD`, and UTC timestamps. PostgreSQL enforces canonical SKU uniqueness across active and inactive products. Concurrent requests for the same canonical SKU produce one creation and a `409` for the duplicate. The product is global and has no stock until inventory is recorded at a store.

Product detail, creation, and updates return the same `ProductResponse` shape with UTC timestamps. Use `GET /inventory/{storeId}/{productId}` for stock balances, subject to store permissions.

Product PATCH updates only supplied fields. The product ID, SKU, currency, and creation timestamp are immutable. Repeating the same effective update preserves `updatedAt`. An overlapping update based on an older row version returns `409`, so the client can fetch the current product before retrying. Deactivation blocks new reservations. Reserved orders retain their reservations, deadlines, and prices. Reactivation permits new reservations. [Product lifecycle rules](business-rules.md#product-lifecycle)

### Orders

| Method and path | Policy | Request and success response | Additional outcomes |
| --- | --- | --- | --- |
| `GET /orders` | `Authenticated`. Optional `storeId` requires `StoreRead` for that store. | `200 Page<OrderSummary>` limited to visible stores. | `400` invalid filters or cursor, `401` missing or invalid credentials, `403` unavailable account or requested store. |
| Planned `GET /stores/{storeId}/orders` | `StoreRead` | `200 Page<OrderSummary>`. | `404` store. |
| `GET /orders/{id}` | Read access to the order's store | `200 Order`. The server resolves the store from the order ID. | `401` authentication required, `403` local account unavailable, `404` invalid or unknown ID or an order outside the caller's store scope. |
| `GET /orders/{id}/events` | Same store read access as order detail | `200 OrderEventHistory` with the committed business transitions in ascending sequence order. | `401` authentication required, `403` local account unavailable, `404` invalid or unknown order or an order outside the caller's store scope. |
| `GET /stores/{storeId}/orders/{orderId}` | `StoreRead` | `200 Order`. | `403` unavailable store, `404` unknown order or order belonging to another store. |
| `POST /orders` | `OrderWrite` for the body store | `CreateOrderRequest` and required `Idempotency-Key`. `201 Order` after commit, `200 Order` on equivalent replay. Both return `Location: /api/v1/stores/{storeId}/orders/{orderId}`. | `400` invalid body or key, unknown or inactive product, or an unsupported total. `401` authentication required, `403` store unavailable to the caller, `409 insufficient-stock` or `idempotency-conflict`, `413` size limit, `415` content type. |
| `POST /orders/{id}/confirm` | `OrderWrite` for the owning store | No body. `200 Order` after commit or on repeat confirmation. | `401` authentication required, `403` missing write access, `404` unknown order or order outside the caller's store scope, `409` expired reservation, conflicting state, insufficient stock, or inconsistent reservations. |
| `POST /orders/{id}/cancel` | `OrderWrite` for the owning store | No body. `200 Order` after commit or on repeat cancellation. | `401` authentication required, `403` missing write access, `404` unknown order or order outside the caller's store scope, `409` expired reservation, conflicting state, insufficient stock, or inconsistent reservations. |

Order detail includes the store ID, committed status, USD total, immutable line quantities and prices, creation time, reservation expiration, and optional closure time. Associates, managers, and viewers can read orders at their assigned active stores. Admins with MFA can also read order history at inactive stores. The ID-only path returns the same `404` for an unknown order and an order outside the caller's store scope.

Order event history returns `orderId` and an `events` array. Each event has `sequence`, `eventType`, UTC `occurredAt`, `actor`, and `correlationId`. The actor has `kind` of `user` or `worker`, with a local `userId` or a `processName` respectively. Sequence 1 is `order.reserved`. Sequence 2, when present, is `order.confirmed`, `order.cancelled`, or `order.expired`. Sequence also orders events that share a timestamp. Failed or replayed commands add no events. A backfilled event can have a null correlation ID if the original ID is unavailable. [History and outbox storage](database.md#order-event-history)

Confirmation accepts a reserved order only when the PostgreSQL UTC time sampled after acquiring the order and inventory locks is strictly before its deadline. It subtracts every item quantity from both on-hand and reserved stock, consumes the reservations, and records the movements and one `OrderConfirmed` event in the same transaction. Repeating a successful confirmation returns the committed order, even after the original deadline. A cancelled or expired order returns `409 order-state-conflict`. A reserved order at or after its deadline returns `409 order-expiry-reached`. [Deadline and lock strategy](database.md#confirmation-and-cancellation-competing-with-expiry)

Cancellation accepts a reserved order strictly before its deadline. It decreases reserved stock by each item's quantity, keeps on-hand stock unchanged, and commits the cancelled order, released reservations, release movements, and one `OrderCancelled` event together. An authorized repeat returns the original cancelled order without writing another movement or event. A confirmed or expired order returns `409 order-state-conflict`. A reserved order at or after its deadline returns `409 order-expiry-reached`.

Order creation, confirmation, and cancellation can return `503 service-unavailable` when PostgreSQL times out or the transaction retry limit is reached. Retry creation with the same idempotency key and cart. Retry confirmation or cancellation by repeating the same action on the same order. [Order transaction retry rules](database.md#order-transaction-locks-timeouts-and-retries)

The local OpenAPI document includes request, creation, and replay examples. The server reads current product prices and snapshots them on the order lines. The order, all stock reservations, and its `OrderReserved` event commit together before the server returns `201`. A failed transaction leaves the idempotency key available for a retry. Confirm deducts the ordered units from both on-hand and reserved. Cancel releases reserved units only. Both commands require a reserved order before its deadline. At or after the deadline, an overdue reserved order holds its stock until the Worker commits expiry. An already completed matching terminal command returns its recorded result even after the original deadline.

### Analytics

| Method and path | Policy | Request and success response | Additional outcomes |
| --- | --- | --- | --- |
| `GET /analytics/sales` | `StoreRead` for every requested store | Comma-separated `storeIds` and required `from` and `to` query parameters. `200` with combined `completedOrders` and `completedSalesUsd`. | `400` invalid scope or window. `401` unauthenticated. `403` if any selected store is unavailable to the caller. |
| `GET /analytics/operations` | `StoreRead` for every requested store | A single comma-separated `storeIds` parameter with 1 to 100 distinct, nonempty UUIDs. `200` with `activeReservations`, `lowStock`, and `hasMoreLowStock`. | `400` invalid scope or unknown query parameter. `401` unauthenticated. `403` if any selected store is unavailable to the caller. |
| `GET /analytics/top-products` | `StoreRead` for every requested store | Same store and time filters as sales, plus optional `limit`. `200` with an array of `productId`, `sku`, `name`, `unitsSold`, and `completedSalesUsd`. | `400` invalid scope, window, or limit. `401` unauthenticated. `403` if any selected store is unavailable to the caller. |
| `GET /analytics/daily-sales` | `StoreRead` for every requested store | Same UTC calendar range and `includeEmpty` as daily orders. `200` with `date`, `completedOrders`, and `completedSalesUsd` by UTC confirmation date. | `400` invalid scope or dates. `401` unauthenticated. `403` if any selected store is unavailable to the caller. |
| `GET /analytics/daily-orders` | `StoreRead` for every requested store | Comma-separated `storeIds`, UTC calendar dates `from` and `to`, and optional `includeEmpty`. `200` with an array of daily counts. | `400` invalid scope, dates, or `includeEmpty`. `401` unauthenticated. `403` if any selected store is unavailable to the caller. |
| `POST /analytics/orders/summary` | `StoreRead` for every requested store | `OrderSummaryRequest`. `200 StoreOrderSummary[]` in request store order. | `400` invalid or duplicate store IDs or invalid time range. `401` unauthenticated. `403` if any store is unavailable to the caller. |

For sales, supply 1 to 100 distinct, nonempty UUIDs in a single `storeIds` value, and supply each timestamp once with seconds, up to six fractional digits, and `Z` or an explicit zero offset. URL-encode a numeric offset's `+` as `%2B`. The range applies to the confirmation timestamp from `from` inclusive to `to` exclusive. The response counts confirmed orders once and sums their immutable USD order totals. Both fields are JSON numbers and are zero for an authorized window with no confirmations. [Sales analytics data model](sales-analytics.md)

```http
GET /api/v1/analytics/sales?storeIds=f7d83b4d-c7f9-4b29-846a-1e0a0d0316c3&from=2026-01-01T00:00:00Z&to=2026-02-01T00:00:00Z
```

Top products combines confirmed line items across the selected stores by product ID. Rank by `unitsSold` descending, then `completedSalesUsd` descending, then product UUID ascending. Sales use the original line quantities and unit-price snapshots. Display names and SKUs come from the current PostgreSQL catalog. `limit` accepts integers from 1 to 100 and defaults to 10. An authorized window with no matching lines returns `[]`.

Sales endpoints serialize USD amounts as exact JSON decimal numbers. Clients that need exact cents should use a decimal-aware JSON parser on the original number token. [Frontend contract](sales-analytics.md#frontend-contract)

Daily orders accepts 1 to 100 distinct store IDs and a range of 1 to 366 days. Both dates use `YYYY-MM-DD` and mark midnight UTC. `from` is inclusive and `to` is exclusive. Each order contributes to its creation date under its current status, so a later closure updates the creation day's counts. Rows combine the selected stores and sort by date ascending. Each row contains `date` and integer counts for `reserved`, `confirmed`, `cancelled`, and `expired`. Dates without orders are omitted by default. `includeEmpty=true` returns every date in the range with zero counts on inactive dates.

Operations uses current committed state. `activeReservations` counts orders still in the reserved state, including overdue orders whose holds have yet to be released. `lowStock` returns up to six recorded store and product balances at or below their reorder thresholds, ordered by greatest shortfall, store ID, then product ID. Each row includes `storeId`, `productId`, `sku`, `name`, `onHand`, `reserved`, `available`, and `reorderThreshold`. `hasMoreLowStock` indicates additional matches. A scope without holds returns a zero reservation count. A scope without low-stock balances returns an empty list and `hasMoreLowStock: false`. Counts and balances use separate PostgreSQL statement snapshots.

```json
[{"date":"2026-01-01","reserved":0,"confirmed":2,"cancelled":1,"expired":0}]
```

`OrderSummaryRequest` contains `storeIds` with 1 to 100 distinct, nonempty UUIDs, and `from` and `to` UTC timestamps with seconds, up to six fractional digits, and `from < to`. Use `Z` or a numeric zero offset. Each `StoreOrderSummary` contains `storeId` and counts for `pending`, `confirmed`, `cancelled`, and `expired`. The established `pending` count represents orders in the `reserved` state. Counts reflect current statuses for orders created from `from` inclusive to `to` exclusive. An authorized store with no matching orders has zero counts. The request returns no partial results when a store is unauthorized.

Analytics endpoints read committed order and inventory records directly from PostgreSQL. A write committed before the relevant query takes its snapshot is visible immediately. [Analytics read consistency and tests](sales-analytics.md#read-consistency)

### Access administration and operations

| Method and path | Policy | Request and success response | Additional outcomes |
| --- | --- | --- | --- |
| `GET /admin/users` | `AdminOnly` | `200 Page<AdminUserSummary>`. | `400` invalid query or cursor. |
| `GET /admin/users/{userId}` | `AdminOnly` | `200 AdminUser`. | `404` user. |
| `POST /admin/users` | `AdminOnly` | `ProvisionUserRequest`. `201 AdminUser`. `Location` points to the user detail route. | `400` validation, `404` referenced store, `409 identity-already-provisioned`, `413` body limit, `415` content type. |
| `GET /admin/users/{userId}/store-memberships/{storeId}` | `AdminOnly` | `200 Membership` for an active grant. | `404` user, store, or active membership. |
| `PUT /admin/users/{userId}/store-memberships/{storeId}` | `AdminOnly` | `UpsertMembershipRequest`. `201 Membership` with the membership URI in `Location` on first creation, `200 Membership` on update, reactivation, or unchanged repeat. | `400` validation, `403` when the caller targets their own account, `404` user or store, `413` body limit, `415` content type. |
| `DELETE /admin/users/{userId}/store-memberships/{storeId}` | `AdminOnly` | No body. `204` once no active grant remains. An existing row is revoked, with its history retained. | `404` user or store. No active membership on a known account/store pair already satisfies the request. |
| `GET /health/live` | `Public` | `200 Health` when the request pipeline responds. | A stopped or stalled process can refuse or time out. External dependency outages leave liveness healthy. |
| `GET /health/ready` | `OperationsOnly` | `200 Health` when the API can serve database-backed requests. | `403` outside the allowed peer network. `503` while starting or draining, or if the required PostgreSQL check fails. Broker downtime alone leaves the API ready. |

Accounts may be provisioned administratively or created pending approval by the invitation endpoint. The first administrative membership grant clears pending status in the same audited transaction. An enabled Admin with verified MFA looks up the target account in the identity provider and submits its exact issuer and subject to `POST /api/v1/admin/users`. `GET /api/v1/users/me` only looks up existing approved application accounts. The API accepts its configured issuer and preserves the subject exactly. PostgreSQL enforces uniqueness for the issuer and subject together. Concurrent administrative creates yield one creation and a `409` for the duplicate. Concurrent onboarding requests for the same eligible identity converge on one pending account.

Provisioning creates a standard user and saves the account, initial memberships, and audit entries in one transaction. Existing stores may receive assignments, with grants suspended while a store is disabled. Reject repeated store IDs. Initial or additional global Admin grants and account disablement use audited operator provisioning in v1.0. No request accepts a global Admin flag. Membership mutations audit actual changes in the same transaction. A role change or reactivation updates `grantedAt`. Repeating an unchanged grant or a completed revoke writes no new access change.

The unversioned `/health/live` and `/health/ready` paths also support infrastructure probes. See [health probes and local OpenAPI](local-health.md) for access rules and inspection commands.

## Request and response schemas

### Requests

| Type | Fields and validation |
| --- | --- |
| `CreateStoreRequest` | `code: string(1-64)` starting with an ASCII letter or digit, followed by ASCII letters, digits, hyphens, or underscores. `name: string(1-200)`, `city: string(1-100)`, `countryCode: string(2)` containing ASCII letters, and optional `region: string(1-100) or null`. Name, city, and region exclude control characters after trimming. |
| `UpdateStoreRequest` | At least one of `name`, `city`, `countryCode`, `region`, or `isActive`. Editable text follows the creation rules, and only `region` accepts `null`. `isActive` is a boolean. |
| `CreateProductRequest` | `sku: string(1-64)` and `name: string(1-200)` are trimmed and exclude control characters. The stored SKU is uppercase. `description` is optional and accepts `null` or up to 1,000 characters after trimming. A blank description is stored as `null`. Description excludes NUL characters. `unitPrice` is a required JSON number in whole cents from `0.00` through `9999999999.99`. `isActive` is an optional boolean and defaults to `true`. |
| `UpdateProductRequest` | At least one of `name`, `description`, `unitPrice`, or `isActive`. Supplied fields follow the creation rules. Use `description: null` to clear the description. Omitted fields keep their current values. |
| `ReceiptRequest` | `storeId: UUID`, `productId: UUID`, `kind: receipt`, `quantityDelta: positive integer`, `reason: string(1-500)` after trimming, with no control characters. |
| `ReorderThresholdRequest` | `reorderThreshold: nonnegative signed 32-bit integer`. |
| `CorrectionRequest` | `storeId: UUID`, `productId: UUID`, `kind: correction`, `quantityDelta: nonzero signed 32-bit integer`, `reasonCode: string(1-64)` matching `[A-Z][A-Z0-9_]{0,63}`, for example `CYCLE_COUNT` or `DAMAGED_STOCK`. |
| `CreateOrderRequest` | One nonempty `storeId: UUID` and `items: OrderLineInput[]` with 1-50 entries. Each item requires a nonempty `productId: UUID` and an integer `quantity` from 1 to 2,147,483,647. A product can appear only once, even when duplicate lines specify different quantities. All stock comes from the same store. |
| `ProvisionUserRequest` | `identityIssuer: string(1–512)`, `identitySubject: string(1–255)`, optional `memberships: InitialMembership[]` defaulting to empty, at most 100. Each `InitialMembership` has `storeId: UUID`, `role: StoreRole`. Accept configured issuers only. Preserve the verified subject's case. |
| `UpsertMembershipRequest` | `role: StoreRole`. `StoreRole` is `viewer`, `associate`, or `manager`. |
| `OrderSummaryRequest` | `storeIds` contains 1–100 distinct, nonempty UUIDs. Both `from` and `to` are required UTC timestamps in ascending order. |

The product create and edit endpoints reject JSON numbers that would silently round or underflow during decimal conversion. Equivalent whole-cent values such as `1.2300` and `12300e-4` are accepted. Fractional cents, including `1e-100`, are rejected. The server never rounds submitted prices to a payable amount.

Send the store and product quantities in the JSON body and the idempotency key in the `Idempotency-Key` header. Extra fields at either level return `400 validation-failed`, including client-supplied prices, currency, totals, status, and per-line store IDs. A missing or malformed key returns `400 invalid-idempotency-key` with an `idempotencyKey` field error.

```json
{
  "storeId": "f7d83b4d-c7f9-4b29-846a-1e0a0d0316c3",
  "items": [
    { "productId": "e04dcdf4-574a-4ccc-9a57-93da3dbcbed5", "quantity": 2 },
    { "productId": "821e31b3-d5ff-47d3-b5ac-ffada59ad15a", "quantity": 1 }
  ]
}
```

### Responses

| Type | Fields |
| --- | --- |
| `Store` | `id: UUID`, `code: string`, `name: string`, `city: string`, `region: string or null`, `countryCode: string`, `isActive: boolean`, `createdAt: timestamp`, and `updatedAt: timestamp`. |
| `StoreWriteResponse` | Same fields as `Store`. |
| `Product` | `id: UUID`, `sku: string`, `name: string`. |
| `ProductListItem` | `id: UUID`, `sku: string`, `name: string`, `unitPrice: number`, `currency: USD`, `isActive: boolean`. |
| `ProductResponse` | `id: UUID`, `sku: string`, `name: string`, `description: string or null`, `unitPrice: number`, `currency: USD`, `isActive: boolean`, `createdAt: timestamp`, `updatedAt: timestamp`. |
| `InventoryBalance` | `storeId: UUID`, `productId: UUID`, `sku: string`, `onHand: integer`, `reserved: integer`, `available: integer`, `updatedAt: timestamp or null`, `reorderThreshold: integer or null`, `isLowStock: boolean`. `available` and `isLowStock` are derived. |
| `InventoryListItem` | `InventoryBalance` fields with a non-null `updatedAt` and `reorderThreshold`, plus `name: string`, `unitPrice: number`, `currency: USD`, and `isActive: boolean`. |
| `InventoryMovement` | `id: UUID`, `storeId: UUID`, `productId: UUID`, `sku: string`, `orderId: UUID or null`, `kind: receipt \| correction \| reserve \| confirm \| cancel \| expire`, `actor: MovementActor`, `occurredAt: timestamp`, `correlationId: UUID` of the original movement, `reason: string or null`, `reasonCode: string or null` for a code recorded on a correction, `onHandDelta: integer`, `reservedDelta: integer`, `before: StockSnapshot`, `after: StockSnapshot`. Each delta is the after quantity minus the before quantity. `StockSnapshot` has `onHand`, `reserved`, and `available` integers. `MovementActor` has either `kind: user` and the local `userId: UUID`, or `kind: worker` and the process `name: string`. |
| `OrderSummary` | `id: UUID`, `storeId: UUID`, `status: reserved \| confirmed \| cancelled \| expired`, `createdAt: timestamp`, `expiresAt: timestamp`, `closedAt: timestamp or null`, `totalAmount: number`, and `currency: USD`. The total is recorded at order creation. |
| `Order` | All `OrderSummary` fields plus `items: OrderLine[]`. Each `OrderLine` has `productId: UUID`, `sku: string`, `quantity: integer`, `unitPrice: number`, and `lineTotal: number`. Lines are returned by canonical SKU ascending. |
| `AccountContext` | `id: UUID`, `createdAt: timestamp`, `isAdmin: boolean` for the current MFA-assured session, `globalStorePermissions: StorePermission[]`, `memberships: AccountMembership[]` with unrevoked grants at active stores. Optional `emailVerified: boolean` from the validated credential. No address or external identity key. |
| `AccountMembership` | All `Membership` fields and `permissions: StorePermission[]` with effective permissions for the store. `StorePermission` is `storeRead`, `orderWrite`, `inventoryWrite`, or `inventoryAuditRead`. Global Admin permissions allow reads and inventory audit across all stores, including historical data from disabled stores. |
| `AdminUserSummary` | Optional `pendingApproval: true` for accounts awaiting approval. `id: UUID`, `isAdmin: boolean`, `createdAt: timestamp`, `disabledAt: timestamp or null`. |
| `AdminUser` | All `AdminUserSummary` fields except `pendingApproval`, plus `identityIssuer: string`, `identitySubject: string`, `memberships: Membership[]` containing unrevoked grants, including assignments suspended by a disabled store. |
| `Membership` | `userId: UUID`, `storeId: UUID`, `role: StoreRole`, `grantedAt: timestamp`. |
| `Health` | `status: ok`. Unhealthy responses use `503 ProblemDetails`. |
| `Page<T>` | `items: T[]`, `nextCursor: string or null`. A `null` cursor signals that there is no next page. |

## Pagination, filtering, and sorting

List endpoints accept `limit` as an integer from 1 to 100 (default 25), an optional `cursor`, and the filters and sort listed below. Use keyset pagination. Positions are opaque, integrity-protected, and bound to the route, actor, store scope, normalized filters, sort, and limit. Repeat those options on each page request. Use `400 invalid-cursor` for an invalid, expired, or mismatched cursor. An ordinary scope revocation on a store route still returns `403`. Results reflect committed data at each request, without a snapshot spanning pages. Newly inserted, changed, or removed rows may change what matches on later pages.

Use one `sort` parameter with an allowlisted field name. Prefix `-` for descending order. Add `id` as a stable tie-breaker in the same direction, using `productId` for inventory balances. All filters are ANDed. Date ranges are inclusive at the `From` value and exclusive at the `Before` value. Reject an empty or reversed range. Omit total counts.

| List route | Filters | Sort fields and default |
| --- | --- | --- |
| `/stores` | `code` exact canonical store code, `search` literal substring of name, code, or city, `isActive` boolean | `code` (default) |
| `/products` | `search` literal substring of name or SKU, `isActive` boolean | `sku` (default), `name` |
| `/stores/{storeId}/products` | `sku` exact canonical SKU, `search` case-insensitive literal substring of name or SKU, `isActive` boolean | `sku` (default), `name` |
| `/stores/{storeId}/inventory` | `sku` exact canonical SKU, `search` case-insensitive literal substring of SKU or name | `sku` (default), `name` |
| `/inventory/low-stock` | `storeId` (required), `productId`, `sku` exact canonical SKU, `search` case-insensitive literal substring of SKU or name | `sku` (default), `name` |
| `/inventory/replenishment` | `storeId` (required), `productId`, `sku` exact canonical SKU, `search` case-insensitive literal substring of SKU or name | `sku` (default), `name` |
| `/inventory/movements` | `storeId` (required), `productId`, `orderId`, `kind`, `occurredFrom`, `occurredBefore` | `occurredAt`, default `-occurredAt` |
| `/orders` | optional `storeId`, `status`, `createdFrom`, `createdBefore` | `createdAt`, default `-createdAt` |
| `/stores/{storeId}/orders` | `status`, `createdFrom`, `createdBefore` | `createdAt`, default `-createdAt` |
| `/admin/users` | `enabled` boolean | `createdAt`, default `-createdAt` |

`GET /stores` accepts `limit`, `cursor`, `code`, `search`, `isActive`, and `sort`. `code` is trimmed and uppercased before exact matching. `search` matches a case-insensitive literal substring of the store name, code, or city. Supply 1–200 characters after trimming, without control characters. `isActive` accepts `true` or `false` and further narrows the caller’s visible stores. Use `sort=code` for ascending order and `sort=-code` for descending order. The unique canonical code and the matching ID tie-breaker give a stable keyset order. The list defaults to 25 results and accepts up to 100. Repeat all filters on cursor requests.

`GET /stores/{storeId}/inventory` accepts `sku`, `search`, `sort`, `limit`, and `cursor` once each. The server trims and uppercases `sku` for exact matching. `search` accepts 1–200 characters after trimming and treats `%`, `_`, and `\` literally. Sorting uses `sku`, `-sku`, `name`, or `-name`, with `productId` in the same direction for ties. The page defaults to 25 results and accepts up to 100.

`GET /products` accepts only `search`, `isActive`, `sort`, `limit`, and `cursor`. `search` matches a case-insensitive substring in either name or SKU. Trim it to 1–200 characters and omit control characters. `%`, `_`, and `\` match literally. Omit `isActive` to include both statuses. `sku`, `-sku`, `name`, and `-name` sort using database text order and then product ID in the same direction. Product cursors expire after 15 minutes and are bound to the Admin account and list options. Repeat the same filters and ordering when following `nextCursor`.

`GET /stores/{storeId}/products` uses the same search, status, sorting, and pagination rules as `GET /products`. An additional `sku` filter trims and uppercases the input for an exact match. Store catalog cursors also bind to the store in the route. Each row includes the current USD unit price and active status. The list reads PostgreSQL directly.

`GET /admin/users` accepts `enabled`, `sort`, `limit`, and `cursor`. Omit `enabled` to include both account states. The list defaults to `-createdAt`, with IDs breaking ties in the same direction. List items omit external identity fields and memberships.

`GET /orders` shows only orders from stores the caller can read. A supplied `storeId` must be a nonempty UUID and requires access to that store. Status accepts `reserved`, `confirmed`, `cancelled`, or `expired`. Both date filters use UTC timestamps with seconds and up to six fractional digits. `createdFrom` includes the boundary and `createdBefore` excludes it. The default is newest first with the order ID in the same direction as the creation time to break ties. The limit defaults to 25 and ranges from 1 to 100. When there are no matches, the endpoint returns `200` with empty `items` and a null `nextCursor`. Use the order detail endpoint for item prices and quantities.

The store list and detail expose all stores to an MFA-authorized Admin. Staff and Viewers can see active stores with an unrevoked assignment, including when a store code filter or a cursor is supplied. Store cursors expire after 15 minutes and are protected using ASP.NET Core Data Protection. Each cursor belongs to the actor, visibility mode, normalized filter, sort, and limit that produced it. Membership visibility is checked again on every page. Use a shared Data Protection key ring within a deployment when running multiple API instances. [ASP.NET Core time-limited payloads](https://learn.microsoft.com/aspnet/core/security/data-protection/consumer-apis/limited-lifetime-payloads?view=aspnetcore-10.0)

## Idempotency and correlation headers

| Header | Contract |
| --- | --- |
| `Idempotency-Key` | Required on order creation. Send one header value of 1-128 ASCII letters, digits, dots, underscores, or hyphens. The value is case-sensitive. Use a fresh key for a new intent and keep the key for attempts to recover the same submission. The scope is the authenticated actor and `orders.create` operation. |
| `Idempotency-Replayed` | On successful order creation, `false` on `201` and `true` on `200` replay. A replay returns the original order ID and its current authorized representation, including a terminal status if one has since committed. |
| `X-Correlation-ID` | The API generates a UUID per request attempt and returns it on every API-generated response, including `204` and errors. Do not trust a client-supplied value. Use the same value in ProblemDetails and structured telemetry. Cross-request order and event IDs provide business correlation. |
| `Location` | URI reference to the created resource under `/api/v1` for `201` creations. It also identifies the original order on a successful create replay. |
| `Retry-After` | Return delay in seconds on `429` and on `503` when a reliable retry delay is known. The retry still follows the operation's idempotency rules. |

Compare the store and normalize order items by product ID and quantity so reordering identical lines does not change the intent. Reusing the scoped key with a different store, product, or quantity after a successful create returns `409 idempotency-conflict`. A failed attempt releases its claim. A concurrent successful attempt may bind the same key. Retain a successful binding with its order. Confirm and cancel have natural replay behavior for the same terminal action. Stock adjustments and account provisioning do not accept an order-create key. After an ambiguous response to an adjustment, reconcile movement history before deciding to submit it again. Middleware and clients must not blindly retry that write.

Simultaneous requests under the same scope wait on the PostgreSQL unique index while the first claim is in progress. After a successful commit, matching requests return the original order with `200` and conflicting payloads return `409`. If the first transaction rolls back, one waiting request acquires the key and the others wait for its outcome. If the client loses the response or times out while waiting, retry with the same key and payload. [Database idempotency protocol](database.md#idempotency-protocol)

## ProblemDetails and status codes

Application errors use [RFC 9457 Problem Details](https://www.rfc-editor.org/rfc/rfc9457.html). The body includes `type` (stable URI reference `/api/v1/problems/{code}`), `title` (stable summary), `status` (HTTP status), `detail` (safe human-readable text), `instance` (unique occurrence URI `urn:uuid:{correlationId}`), `code`, and `correlationId`. The URI reference names a problem type and does not require a new controller. Clients branch on `code` or `type` and use `detail` for display. Exclude raw credentials, internal exceptions, database identifiers, and data from inaccessible stores. Intermediary-generated transport errors may lack this envelope.

API-generated `400` responses include a nonempty `errors` object mapping fields such as `items[1].quantity`, `limit`, `cursor` or `idempotencyKey` to arrays of safe messages. Display `body`, `query` and `request` errors at form level when a specific field cannot be identified safely. The API returns `application/problem+json` with `Cache-Control: no-store` and the same correlation UUID in the body and response header. See the [request validation audit](api-integration-matrix.md#request-validation-audit).

| Status | Code or behavior |
| --- | --- |
| `400 Bad Request` | `validation-failed` for invalid input, unknown cart products, malformed JSON, or a request body where none is accepted. `invalid-idempotency-key` for a bad or missing create key. `invalid-cursor` for cursor errors. |
| `401 Unauthorized` | `authentication-required` for missing, invalid, expired, or revoked credentials. Include `WWW-Authenticate: Bearer` with a standard bearer error where applicable. |
| `403 Forbidden` | `forbidden` for an authenticated identity without an enabled account, insufficient role or store scope, or a failed Admin assurance requirement. |
| `404 Not Found` | `not-found` for a missing resource under an authorized scope, including a child ID outside the authorized parent path. |
| `405 Method Not Allowed` | `method-not-allowed` with `Allow` for the matching route. |
| `409 Conflict` | `store-code-conflict`, `store-update-conflict`, `product-sku-conflict`, `product-update-conflict`, `insufficient-stock`, `inventory-balance-conflict`, `inventory-update-conflict`, `idempotency-conflict`, `order-expiry-reached`, `order-state-conflict`, `order-reservation-conflict`, or `identity-already-provisioned`. The expiry code applies to a reserved order at or after its deadline. An already committed conflicting terminal state uses `order-state-conflict`. |
| `413 Content Too Large` | `request-too-large`. Reject before running a mutation. |
| `415 Unsupported Media Type` | `unsupported-media-type` when a JSON body operation receives a different media type. |
| `429 Too Many Requests` | `rate-limit-exceeded` with `Retry-After`. |
| `500 Internal Server Error` | `internal-error` with generic detail. Correlate with restricted server telemetry. |
| `503 Service Unavailable` | `service-unavailable` when an authoritative operation cannot be completed or readiness fails. A broker outage alone does not fail a valid database-backed operation. |

An insufficient-stock response uses status `409` and `Content-Type: application/problem+json`.

```json
{
  "type": "/api/v1/problems/insufficient-stock",
  "title": "Insufficient stock",
  "status": 409,
  "detail": "At least one requested line exceeds the available quantity. Review the cart and try again.",
  "instance": "urn:uuid:5df7abef-15b5-4932-9acc-e0a2e6179893",
  "code": "insufficient-stock",
  "correlationId": "5df7abef-15b5-4932-9acc-e0a2e6179893"
}
```

## Endpoint validation and diagnostics

- Use typed Minimal API request DTOs and Data Annotations for field constraints. Use stable field paths and messages in `errors`. JSON binding requires camelCase names, rejects duplicate or unknown properties, and accepts enum names as strings. Required constructor parameters and non-nullable members follow the DTO declarations. Repeated query keys and bodies on routes with no body contract return `400`.
- Pass the handler's `CancellationToken` to cancellable reads, writes, and other I/O. ASP.NET Core binds it to `HttpContext.RequestAborted`. A client disconnect during a request does not generate a ProblemDetails body. A disconnect after a transaction commits still requires the endpoint-specific replay or reconciliation rules.
- API request logs use JSON and include the generated correlation ID, HTTP method, route template, status, duration, and whether the request was aborted. The error handler records the exception type for unexpected failures and returns a generic `500` response. Request logs omit request bodies, query strings, and client-supplied correlation IDs.

## Implementation verification

- Publish an OpenAPI contract covering each operation, policy, schema, response code, and applicable header. Check that implementation responses match it, including `401` challenges, empty `204` responses, and `Location` paths.
- Test positive and negative authorization on every protected route. Include parent/child store mismatches, filtered lists, retries after revocation, and Admin without a stock-write assignment.
- Test deterministic pagination over tied sort values, tampered cursors, the empty last page, malformed bounds, and requests at and above the limits.
- Use real PostgreSQL to verify rollback on a later cart line, replay after a lost response, conflicting carts under one key, terminal replay, and the exact expiry boundary. Verify all error paths return the matching correlation header and stable ProblemDetails code without leaking protected data.
