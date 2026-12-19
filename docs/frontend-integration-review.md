# Frontend-to-backend integration review

## Scope and result

The authenticated workspace uses same-origin `/api/v1` requests through the shared typed client. The Vite development proxy forwards those requests to ASP.NET Core. PostgreSQL supplies committed order, inventory, store and catalog data. Keycloak supplies the signed local credential. The application uses the backend account profile to determine which controls to offer and the API independently authorizes every protected request.

The live workspace now starts at `/app`. The sample dashboard, catalog, orders and inventory are available at `/sample` only in explicitly enabled Vite development demo mode. The [public site and demo](checkpoint-i-plus/frontend-auth-audit.md) operate independently of the business APIs. Authenticated screens use live API query states, including real zero values and empty result sets. Production builds require authentication configuration for workspace access and do not enable the development fixtures.

## Screen and API coverage

Paths below are relative to `/api/v1`. The [API integration matrix](api-integration-matrix.md) covers endpoint-level authentication, authorization, validation, persistence, and concurrency cases.

| Screen | Read and write APIs | Authorization and UI behavior |
| --- | --- | --- |
| Authentication and shell | `GET /users/me`, `GET /stores`; OIDC login and logout | No workspace until account verification succeeds. The server supplies effective MFA-aware Admin and membership grants. The store selector uses the actual directory. |
| Overview | `GET /analytics/sales`, `GET /analytics/operations`, `GET /orders` | Authorized store IDs, committed sales, current reservation and low-stock data, and recent orders. Separate panel loading, error, empty and fetched-at states. |
| Stores and details | `GET /stores`, `GET /stores/{id}`, `POST /stores`, `PATCH /stores/{id}` | Backend scopes reads and requires verified Admin for writes. Server cursor, search and status are used. Forms retain rejected drafts. |
| Products | `GET /products`, `GET /products/{id}`, `POST /products`, `PATCH /products/{id}`; `GET /stores/{id}/products` for staff | Effective Admin grant selects the administration API. Staff use a store-scoped catalog. Price and validation use exact decimal client contracts and server enforcement. |
| Inventory | `GET /stores/{id}/inventory`, `GET /stores/{id}/inventory/{productId}`, `GET /stores/{id}/products`, `POST /inventory/adjustments` | Active store and inventory-write grant govern adjustment controls. Server checks balances and concurrency. An unknown write outcome requires reconciliation. Physical, reserved and available quantities remain distinct. |
| Movement history | `GET /inventory/movements`, `GET /stores/{id}/products`, `GET /stores/{id}/products/{productId}` | Requires inventory audit access. UTC ranges, store/product/type filters, server cursors, stored reason and available actor data. |
| Orders | `GET /orders`, `GET /stores` | Scoped results and UTC creation-date filters, stable backend cursor, status and empty/error handling. |
| Create order | `GET /stores`, `GET /stores/{id}/products`, `GET /stores/{id}/inventory/{productId}`, `POST /orders` | Requires an active store assignment with order-write access. Estimates are advisory. The backend prices, reserves and deduplicates requests using an idempotency key. |
| Order detail and actions | `GET /orders/{id}`, `GET /orders/{id}/events`, `GET /stores/{id}`, `POST /orders/{id}/confirm`, `POST /orders/{id}/cancel` | Server conceals out-of-scope orders. Status/deadline and store-write permissions govern available controls. Stale or conflicting writes trigger detail/event and dependent-data refresh. |
| Analytics | `GET /analytics/daily-sales`, `GET /analytics/daily-orders`, `GET /analytics/top-products`, `GET /inventory/low-stock`, `GET /analytics/operations` | Exact USD values and explicit UTC windows. Scope authorization is handled by the API. The stock panel uses current availability independent of the selected sales dates. |

## Corrected integration defects

| Finding | Correction |
| --- | --- |
| Product writes invalidated the catalog list alone. Pickers, movement product labels, inventory rows, low-stock data and top-product names could retain outdated catalog fields. | Centralized resource-to-query invalidation across all dependent views. |
| A successful idempotency replay can return a confirmed or cancelled order. The create flow invalidated reservation and daily-order reads but missed sales and existing order details/history. | Reconcile the order ID, lists, inventory, dashboard, and all analytics caches after a successful response, including replays. |
| Store lifecycle changes refreshed the store list only. The account profile omitted suspended memberships, so reactivating a store did not restore eligible UI actions until another login. | Invalidate dependent scoped reads and refresh the effective account profile in the background on a store status change. Backend enforcement remains authoritative. |
| The order list used only its filters for the query key even when the accessible-store set changed. | Include the sorted accessible-store IDs in the cache key and reset pagination for the updated scope. |
| Cached catalog selections remained usable while authorization was being rechecked, and a not-found response retained the old options. | Disable confirmation during rechecking or read failure and conceal options following denial or not-found responses. |
| Some directory failures offered the same retry control for both temporary failures and permission denials. An analytics refresh used the old directory snapshot. | Apply shared read-error feedback and refresh the directory before refreshing analytics. |
| The authenticated shell displayed the sample-data badge for an unrecognized route. | Determine sample mode from the actual session. |
| The Redis-enabled backend liveness test fixture lacked the required catalog namespace, causing startup validation to fail before testing liveness. | Set a dedicated test namespace and preserve the runtime configuration requirement. |

## Query consistency

| Successful or reconciled operation | Invalidated read groups |
| --- | --- |
| Store create/edit/status change | Directory, accessible stores, scoped catalog/pickers, inventory, orders, dashboard and analytics; update the returned store detail immediately. |
| Product create/edit/deactivate | Catalog, product picker and movement filter, inventory, dashboard operations, low-stock and top-product queries; update returned product detail. |
| Inventory adjustment | Inventory balances, order stock checks, movement history, dashboard operations and low-stock analytics. |
| Order create/replay | Order lists, returned order detail and event history, inventory/movements, dashboard and analytics. |
| Confirm/cancel or conflicting closure | Lists, inventory/movements, dashboard and analytics; reconcile order detail and reload event history. |

Write requests remain non-retrying except explicit same-intent recovery by the application. Cache invalidation occurs after the response or ambiguous/conflicting order closure reconciliation. Cached frontend reads are session-scoped. The API reads committed records for sales and operations, with each query or panel reflecting its own read time.

## Remaining UI limitations

- Account and membership administration exists in the backend but has no implemented frontend administration page. The local manager account cannot perform Admin-only writes.
- The backend exposes reorder-threshold editing and replenishment quantities. The current frontend displays thresholds and low-stock quantities but lacks those dedicated editing and replenishment workflows.
- The live orders page has no CSV export. CSV export is a feature of the explicit sample workspace.
- Analytics limits a combined selection to 100 stores. Network low-stock displays up to six urgent balances; choose a store for the full paginated list.
- Background changes in another session are reflected on subsequent reads or explicit refresh. There is no WebSocket or polling-based live UI update. The backend checks current grants on every request; the client profile is refreshed at sign-in and after local store lifecycle changes.
- A cart's price snapshot before submission is an estimate; the persisted order response is the authoritative price. The application does not automatically alter quantities after stock conflicts.

## Verification

The browser regressions use controlled provider and API responses for precise error, loading, conflict, retry and mutation scenarios. The backend integration tests use real disposable databases and signed test credentials to verify the actual HTTP contracts and committed records. The live smoke script exercises the real local Keycloak, Vite proxy and API without creating records in the developer's database. It checks all six primary pages, store details, inventory movement history, order creation catalog reads, analytics report endpoints, protected API challenges, cross-store and Admin denial, missing order/event resources and logout.

Run from the repository root.

```powershell
dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj --no-restore
Push-Location frontend
try {
    npm run check
    npm run build
    npm run test:e2e
    node --use-system-ca scripts/smoke-local-auth.cjs
} finally { Pop-Location }
```

The live smoke requires the [local sign-in stack](local-sign-in.md). It uses a manager account and the existing database contents. Positive Admin mutations and nonempty order detail/lifecycle scenarios are covered by the browser fixtures and backend integration tests; the manager smoke performs live reads and denial checks.

### Observed results

- Frontend production build, ESLint, formatting, and strict TypeScript checks passed.
- All 113 unit and component tests passed.
- All 56 browser cases in the full regression run passed. The additional store-scope cache isolation regression passed in a focused run, for 57 passing browser cases in total.
- The full backend integration run completed 476 cases, with 475 passing and one failing because its Redis liveness fixture omitted the required catalog namespace. Both liveness cases passed after the fixture correction. The entire backend suite was not repeated after that test-only fix.
- The expanded real local authentication and API smoke test passed. It verified the dashboard's live report requests, all six primary pages, store detail, gated movement history, order creation catalog reads, anonymous `401`, unauthorized `403`, missing order and event `404`, and logout.

The backend test build emitted NuGet vulnerability-feed retrieval warnings because the advisory service was unavailable. These are separate from the test outcomes.
