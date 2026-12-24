# RetailFlow frontend architecture

See [HTTP security and deployment](../docs/http-security.md) for HTTPS upstream requirements, exact frontend origins, CSP and provider connection settings.

RetailFlow uses a React and TypeScript single-page app built with Vite. Signed-in workspace pages read live data from the API. Serve the deployed build and proxy `/api/v1` on the same HTTPS origin. [Design system](DESIGN-SYSTEM.md) · [Frontend ADR](../docs/adr/0006-react-frontend.md) · [REST API contract](../docs/api-contract.md)

See the [accessibility audit and regression checks](ACCESSIBILITY.md) for responsive layout, keyboard, contrast, and feedback conventions.

See the [frontend-to-backend integration review](../docs/frontend-integration-review.md) for the route-to-API mapping, query invalidation rules, and current UI limitations.

## Run locally

For a connected workspace with Keycloak and a fictional development account, use the [RetailFlow local sign-in quickstart](../docs/local-sign-in.md). Its registered origin is [https://localhost:5173](https://localhost:5173/).

Vite accepts only the documented public `VITE_` names. Unknown names stop the build. `DEV_` proxy and TLS options stay in the Vite process. Never put credentials or secret substitutions in public fields or assets. See [secret management](../docs/secret-management.md).

Use Node.js 24 LTS and npm. From the repository root, run the following commands to start Vite on its own.

```sh
cd frontend
npm ci
npm run dev
```

Open the Vite URL to browse the public site. No provider, account or running API is needed for Home, Features, Architecture, Live Demo or Get Started. The public demo uses only deterministic fictional fixtures and offers no write operations. Get Started explains [invitation-only enrollment](../docs/checkpoint-i-plus/registration-design.md). There is no public account creation endpoint.

For a connected workspace, use the quickstart above or copy `.env.example` to `.env.local`, configure the OIDC settings and restart Vite. For the separate development fixture workspace at `/sample`, leave the three OIDC values empty and set `VITE_DEMO_MODE=true`. Production ignores this flag. It never enables access to `/app`. TypeScript, Vite and Vitest resolve `@/` from `src/`.

| Workspace route | Content |
| --- | --- |
| `/app` | Live Overview with confirmed sales and orders, active holds, low-stock balances, and recent orders. |
| `/app/stores` | Live store directory with search, status filters, and cursor pagination. |
| `/app/stores/:storeId` | Store location, status, and timestamps. MFA-authorized admins can edit, deactivate, or reactivate stores. |
| `/app/products` | Shared product catalog with SKU and name search, status filter, sorting, and cursor pagination. |
| `/app/inventory` | On-hand, reserved, and available stock by store. |
| `/app/inventory/movements` | Store audit history with product, UTC date, and movement-type filters and cursor pagination. |
| `/app/orders` | Live order history with store, status, and UTC creation-date filters. CSV export belongs to the separate development fixtures. |
| `/app/orders/:orderId` | Store, recorded order status and total, item price snapshots, reservation deadline, and event history. |
| `/app/orders/new` | Live order creation for stores where the account can reserve stock. |
| `/app/analytics` | Live confirmed-sales and daily-order charts, ranked products, and low-stock balances. |
| `/app/settings` | View the verified account, membership count and sign out from the user menu. |

The current store lives in the `store` query parameter. The workspace uses the authenticated store directory and carries the selected store between Overview, Inventory, Orders, Products, and Analytics. The user menu shows the signed-in identity and provides sign-out. Demo mode shows a sample identity and data.

The Stores page searches by name, code, or city. Applied search and status filters stay in the URL and carry through detail navigation. **Load more stores** follows the opaque API cursor in batches of 25. Store write controls require the API’s MFA-assured Admin grant. Store access is checked again on every API request. [Store API](../docs/api-contract.md#session-context-stores-and-inventory) · [Permissions](../docs/authorization.md#permissions-matrix)

The Products page sorts by SKU or name and loads 25 rows at a time. Staff use an authorized store to access the shared catalog. Admins use the Admin catalog endpoint. Search, status, and sort stay in the URL. The API client preserves exact USD decimals and the page formats them from integer cents. [API contract](../docs/api-contract.md#pagination-filtering-and-sorting)

MFA-authorized Admins can add products, edit name, price, and description, and confirm deactivation from the catalog. SKU is fixed after creation. Prices use a decimal point and up to two fractional digits. New products are active. Deactivation blocks new reservations while existing reservations continue through their order lifecycle. [Product API](../docs/api-contract.md#product-administration)

Inventory requires a selected store. Search matches product name or SKU on the server, and **Load more balances** follows the API cursor in pages of 25. Changing stores keeps the search term and starts a new result list. The page shows recorded balances, including zero stock. On hand is physical stock, reserved units are held for orders, and available is the difference. The API marks a balance as low stock when available units are at or below the reorder threshold. [Inventory API](../docs/api-contract.md#inventory-balance-lookup)

Managers with inventory write access at the selected active store can use **Adjust stock** to receive or correct a catalog product. A receipt requires a positive whole number and a reason. A correction requires a signed, nonzero whole number and an uppercase reason code. The preview uses the last loaded balance and the server validates the live balance. After a conflict, refresh that balance and review the draft before saving again. If the save outcome is unknown, review the product’s recent movements before submitting another adjustment. Successful writes refresh the inventory list and show the committed quantities. [Adjustment API](../docs/api-contract.md#inventory-adjustments)

Open **Movement history** from Inventory. Managers can audit assigned active stores, and MFA-authorized Admins can also audit inactive stores. The date filters include the selected UTC days, and the API receives an exclusive upper bound at midnight after the final day. Use **Previous page** and **Next page** to navigate 25 records at a time. Filters stay in the URL and changing a filter starts at the first page. Rows show separate on-hand and reserved deltas, the reason when recorded, and the local user ID or worker process. [Movement history API](../docs/api-contract.md#inventory-movement-history)

Store forms validate input before sending, keep the draft after a failed save, and focus the first invalid field or the form-level error. Duplicate-code errors appear on the store code field. Deactivation opens a confirmation that explains the impact and focuses Cancel first.

### Review orders

Orders lists records from stores the account can read. Use **Current store**, the status filter, and UTC creation dates to narrow the results. The through date includes the full selected day. Pagination shows up to 25 orders at a time, newest first. The total comes from the recorded order. Select an order number to see its line items, then use **Back to Orders** to return with the same filters. Direct detail links are restored after sign-in. [Order API](../docs/api-contract.md#orders)

The order detail shows the original price snapshots and committed business events in sequence. Confirm and cancel are available to accounts with order write access at the active store while the order is reserved and before its deadline. The dialogs explain how the action affects stock and prevent a second submission while the request is in flight. The server checks current permissions, state, and the database deadline on every command. A conflict shows the current server status when it can be loaded, including a passed deadline with expiration still pending. The order, event history, and inventory reads refresh after either outcome. [Order API](../docs/api-contract.md#orders)

### Create orders

Open **Create order** from Orders and select an active store where your account has order write access. Add up to 50 distinct active products by name or SKU. The cart shows a catalog-price estimate and checks available stock for the selected store. The order API checks current stock and records current unit prices at reservation time.

Each submission gets an idempotency key saved with its store and quantities in the current browser tab. A retry uses the same key for the same payload. If the response is interrupted, the form locks the saved cart until a same-key retry resolves it, including after a reload in the same tab when session storage is available. A stock rejection refreshes availability and allows edits. Changing the store, products, or quantities after a confirmed rejection creates a fresh key on the next submission. [Order API](../docs/api-contract.md#orders)

### Analytics reports

Analytics starts with the latest 30 UTC dates, including today. The through date includes the full UTC day. The daily APIs accept ranges up to 366 days and selections up to 100 stores. Confirmed sales and top products use confirmation dates and recorded prices. Daily order counts use creation dates and current statuses. Each chart has a table with exact values. Low stock shows current on-hand, reserved, and available units regardless of the reporting dates. A selected store has a paginated list. The all-store view shows up to six balances with the greatest shortfalls.

Each panel shows when the browser received its data and supports refresh. The APIs read committed PostgreSQL data per query, so panels may reflect different commits. The asynchronous order projection is separate and does not supply these reports. [Analytics API](../docs/api-contract.md#analytics) · [Read consistency](../docs/sales-analytics.md#read-consistency)

### Overview metrics

Confirmed sales and confirmed order count use the same `GET /analytics/sales` response, filtered by UTC confirmation time. The 7-day and 30-day options include the current UTC day through the end time shown. The start boundary is midnight UTC, inclusive. The recorded end time is exclusive. **Refresh** moves the end of the window forward.

Active reservations count orders whose stock is still held, including overdue holds awaiting release. Low-stock products show up to six store and product balances with availability at or below the reorder threshold, ordered by largest shortfall. Both come from `GET /analytics/operations`. Recent activity shows the six newest created orders from `GET /orders`, with their current status. These views cover all dates.

Each panel shows when the browser received its latest successful API data. Panels read committed PostgreSQL records independently, so timestamps can differ. The snapshot stays on screen until a user refreshes or changes scope or period. [API contract](../docs/api-contract.md#analytics) · [Analytics consistency](../docs/sales-analytics.md#read-consistency)

The shell uses regular page links with an active-page indicator and a skip link to the main region. Client-side page changes move focus to the destination heading. Escape dismisses the mobile navigation drawer or user menu and returns focus to the trigger. Changing stores on the current page keeps focus on the selector. [React Router navigation](https://reactrouter.com/api/components/NavLink) · [Radix Dropdown Menu](https://www.radix-ui.com/primitives/docs/components/dropdown-menu)

| Setting | Local behavior |
| --- | --- |
| `DEV_API_PROXY_TARGET` | Vite forwards requests under `/api` to `http://127.0.0.1:5080` by default. Override the target for a different local API port. Browser code uses relative `/api/v1` URLs. |
| `DEV_TLS_CERT_FILE` and `DEV_TLS_KEY_FILE` | Optional paths to trusted localhost PEM files. Set both for `https://localhost:5173`, the registered local origin. |
| `VITE_OIDC_PROVIDER` | `keycloak` (default) or `auth0`. Auth0 receives the API audience as an authorization parameter. Keycloak supplies it through its audience mapper. |
| `VITE_OIDC_ISSUER`, `VITE_OIDC_CLIENT_ID`, `VITE_OIDC_AUDIENCE` | Public settings for the identity provider and API resource. Configure them together. |
| `VITE_DEMO_MODE` | Optional development-only preview when the provider is unset. Defaults to `false`. |

Use `.env.local` for machine-specific settings. Values prefixed with `VITE_` are public browser configuration. Keep credentials and private TLS files out of the checkout and frontend bundle. [RetailFlow local configuration](../docs/local-configuration.md) · [Vite environment variables](https://vite.dev/guide/env-and-mode.html)

| Command | What it runs |
| --- | --- |
| `npm run check` | ESLint, Prettier check, strict TypeScript checking, and Vitest. |
| `npm run lint` / `npm run format` | ESLint with zero warnings allowed or Prettier formatting for the scaffold. |
| `npm test` / `npm run test:watch` | Vitest once or in watch mode. |
| `npx playwright install chromium --only-shell` | Install the headless browser required by the smoke test. |
| `npm run test:e2e` | Test public pages, registration, roles, session failures and staff workflows in Chromium. The auth tests intercept provider and account API responses. Both E2E Vite modes disable the development API proxy. |
| `npm run test:e2e:stack` | Build the test host with locked .NET dependencies and run Chromium against disposable Keycloak, PostgreSQL and the real API. |
| `npm run build` | Type-check and produce the static build in `dist/`. |
| `npm run preview` | Preview the built app locally after building. |

### Isolated Playwright tests

From a clean checkout, use Node 24 and npm. The stack suite also requires the .NET SDK in [global.json](../global.json), local Docker with Linux containers and access to NuGet and the container registries on first run. Leave `RETAILFLOW_TEST_POSTGRES` and `RETAILFLOW_TEST_RABBITMQ` unset. No Compose services, development credentials, local certificates or environment files are needed.

```sh
cd frontend
npm ci
npm exec -- playwright install chromium --only-shell
npm run test:e2e
npm run test:e2e:stack
```

On Linux runners install system dependencies with `npm exec -- playwright install --with-deps chromium --only-shell`. In Windows PowerShell use `npm.cmd` if script execution is restricted. The [PR job](../.github/workflows/ci.yml) runs both suites on Ubuntu with frontend checks and a production build. Use `npm run test:e2e:stack -- --grep manager` for one journey. Keep ports 4174 and 4175 available for the fast suite and 4176 for the stack. Run only one stack invocation at a time. Vite refuses occupied ports. Stack tests use a single worker because Keycloak accepts the exact callback on `http://127.0.0.1:4176`.

The stack command builds into `TestResults/playwright-host` independently of Coverlet. Each stack test starts its own [test host](../tests/RetailFlow.IntegrationTests/PlaywrightEnvironment.cs). Testcontainers starts `postgres:19.0-alpine3.25` and `quay.io/keycloak/keycloak:26.8.4` on random loopback ports. The host applies EF migrations, seeds a new database and imports a separate realm. It checks the issuer over HTTPS before announcing the Kestrel endpoint. The browser and API trust the ephemeral provider key or certificate only for this run. Vite ignores local environment files and proxies API requests only to this host. Each fictional account gets a distinct random password and TOTP seed over stdin. Keep Docker and host clocks synchronized for the 30-second codes. The disposable realm uses [Keycloak step-up authentication](https://www.keycloak.org/docs/latest/server_admin/#_step-up-flow). The API requires a signed level-2 ACR and a database Admin grant for product creation. Do not enable tracing, log request bodies or persist authenticated browser state.

Use [the workspace fixture](e2e/stack/fixtures.ts) in `e2e/stack/*.stack.ts`. Destructure `page`, `seed` and `signIn` from `workspace`. Call `await signIn('manager', '/app/orders/new')` or use `admin`, `associate` or `viewer` with an appropriate route. The helper checks PKCE, callback destination, password and OTP login, and the resolved account permissions. Use `seed.north`, `seed.south`, `seed.mug` and `seed.tea` for names and IDs. The manager can access both stores. The Associate can place and close orders only in Harbor North. The viewer can read Harbor North only. Initial mug and tea balances are 8 and 12 in North, 0 and 5 in South.

| Isolated journey | Evidence checked |
| --- | --- |
| [Product and receiving](e2e/stack/catalog.stack.ts) | Admin creates a $17.95 plate and signs out. A manager receives 15 units. The movement records the reason, deltas and both snapshots. The manager corrects the count by −2, verifies 13 available and checks both reasons, the actor and timestamp in movement history. |
| Associate recovery | Correct a two-line shortage. Forward the real POST and drop its committed response. Recover the same ID with the original key, confirm it, cancel a second order and verify stock. |
| [Confirmation](e2e/stack/orders.stack.ts) | Two mugs and one tea produce one confirmed order worth $28.90. Verify remaining stock, daily status, ranked SKU quantities, sales and an empty second store report. |
| Cancellation | Three teas move from available to reserved and back. Daily status moves from reserved to cancelled. Both stages produce zero sales. |
| Insufficient stock | Request 13 teas when 12 exist alongside a valid mug line. Check HTTP 409, retained quantities, no partial holds and no orders or sales. |
| Unauthorized receipt | A viewer sees no adjustment control. A direct write under the same identity returns HTTP 403. A fresh authenticated read confirms the original stock. |

Run `npm run test:e2e:stack -- --repeat-each=2` to repeat every scenario with fresh containers. Dates for daily assertions come from the created order in UTC. No production accounts or fixed calendar dates are required.

Prefer scoped roles and labels, the shared [product picker](e2e/support/orders.ts) and `inventoryRow`. Wait for the actual UI result or arm a response listener before clicking. The [environment helper](e2e/stack/environment.ts) closes Chromium through the fixture, closes Vite and ends the host input stream even after failures. The host disposes the API and both containers. No shared database reset or Docker prune is required. On startup failure check `docker info`, image availability and occupied ports. Cold pulls can be done ahead of time with `docker pull` for the two images above. Keep the Testcontainers resource reaper enabled for interrupted runs.

### Checking identity and data boundaries

The browser suite runs separate servers for anonymous fixtures and simulated OIDC. Tests wait on visible UI, responses or provider events. The registration journey starts at the demo, follows Sign Up, and verifies that only a bodyless onboarding request follows the account lookup. A viewer remains read-only despite conflicting provider role claims and URL parameters. A failed onboarding request requires explicit retry.

For real Keycloak and PostgreSQL checks, follow the [local invitation and manager smoke instructions](../docs/local-sign-in.md). The scripts use the local TLS trust store and generated fictional identities. They verify pending store and administrator denials and approved manager access. The role grant transaction runs separately in isolated .NET integration tests.

## Dependencies

| Runtime dependency | Responsibility |
| --- | --- |
| `react`, `react-dom` | Components, context for the session adapter, and local UI state. |
| `react-router` | Browser routing, nested layouts, and lazy route modules. |
| `@tanstack/react-query` | Request deduplication, freshness, cancellation, and mutation invalidation. |
| `oidc-client-ts` | One provider-neutral OIDC client for local Keycloak and hosted Auth0. |
| `lossless-json` | Preserve numeric tokens when decoding and encoding money-bearing API payloads. |

The workspace currently uses React, React DOM, React Router, Radix Dialog and Dropdown Menu, and Lucide icons. Add the remaining runtime dependencies when the corresponding features use them. Use native `fetch`, HTML forms, and CSS Modules. Vite, TypeScript, ESLint, Prettier, Vitest, and Playwright are development dependencies. [React Router](https://reactrouter.com/api/data-routers/createBrowserRouter) · [TanStack Query defaults](https://tanstack.com/query/latest/docs/framework/react/guides/important-defaults) · [OIDC client settings](https://authts.github.io/oidc-client-ts/interfaces/UserManagerSettings.html) · [Lossless JSON](https://github.com/josdejong/lossless-json)

## Folder structure

```text
frontend/
  README.md
  src/
    main.tsx
    app/                 Router, providers, route guards, shared layouts
    features/
      stores/            Store selection and directory
      catalog/           Store product reads
      inventory/         Balances, replenishment, adjustments, audit
      orders/            Cart, order list, detail, history, commands
      analytics/         Report filters, queries, and tables
      admin/             Store, product, and access administration
    shared/
      api/               Fetch transport, Problem Details, pagination, money codecs
      auth/              OIDC adapter and session lifecycle
      ui/                Accessible UI primitives and common view states
      styles/            Global reset, typography, and CSS tokens
  e2e/                   Playwright journeys and fixtures
```

Keep a feature's route screens, endpoint adapters, query keys, forms, validators, and tests together. The app composes feature routes. Features import shared modules and expose explicit entry points when another feature needs them. Shared modules depend only on other shared modules or external packages. Keep endpoint DTOs at the HTTP boundary and map into view models where their shapes differ. Use the API contract and development OpenAPI document to check DTO changes. Add a generator if keeping handwritten DTOs in sync becomes a recurring cost. [API schemas](../docs/api-contract.md#request-and-response-schemas)

## Routing and state

One `createBrowserRouter` separates [public navigation](src/app/public/PublicLayout.tsx) from the guarded workspace. Public routes include `/`, `/features`, `/architecture`, `/demo` and its five child pages, `/login` and `/register`. Sign In loads the session adapter on demand. Missing or invalid provider configuration shows a local explanation. A failed discovery request leaves the public links usable. The callback and logout URLs remain `/auth/callback` and `/signed-out`.

The former `/sign-in` and `/overview` paths redirect to `/login` and `/app`. Existing feature links such as `/orders/:orderId` and `/inventory/movements` redirect to the same path under `/app` with safe filters. Replace old root dashboard bookmarks with `/app?store=…`. Public root URLs always open Home. Unknown paths and malformed resource IDs show the public 404 screen. A valid resource ID still requires authorization and can return an API-level missing-resource state.

Vite development and preview serve the SPA with HTTP 404 for unknown document paths. See the [audit and route checks](../docs/checkpoint-i-plus/frontend-auth-audit.md).

### Public site and static hosting

The [homepage](src/app/public/Home.tsx) includes an interactive, fictional week of store activity. Select Dashboard, Inventory, Orders or Analytics, change the store, or filter recent orders. The preview uses local state, the shared table and status badges. It does not import the session or query staff APIs. Available stock equals on hand minus reserved. The low-stock flag includes equality with the reorder threshold, matching [InventoryService](../src/RetailFlow.Application/Inventory/InventoryService.cs). The full read-only demo at `/demo` has a separate two-week dataset and dedicated pages for stores, products, inventory, orders and analytics. Try `/demo/inventory?store=DT01` for a scoped view. See the [demo architecture](../docs/checkpoint-i-plus/demo-architecture.md) and [acceptance checks](../docs/checkpoint-i-plus/demo-acceptance.md).

The [Features](src/app/public/Features.tsx) and [Architecture](src/app/public/Architecture.tsx) pages load on demand. The architecture diagrams distinguish the [order transaction](../src/RetailFlow.Infrastructure/Persistence/PostgresOrderCreation.cs) from [Worker processing](../src/RetailFlow.Worker/Program.cs). See [messaging limits](../docs/messaging-reliability.md) and [sales calculations](../docs/sales-analytics.md).

1. Set `VITE_PUBLIC_SITE_URL` to the intended public HTTPS origin before building to emit absolute Open Graph URLs and a share image. Leave it unset for local development. Titles, descriptions and indexing directives are included in the HTML either way. The client updates them on navigation. Only fixed route names enter metadata. Some link previews may omit the SVG image.
2. Run `npm run build`. Serve the contents of `dist/` from the site root. The build emits separate HTML entry documents for public content, a generic `private.html` for authentication and staff paths, and `404.html`. They share the React assets. JavaScript is required for the interactive site.
3. For the [non-root container build](../docs/dependency-security.md#runtime-boundaries), use port 8080 internally. For standalone Nginx, install [nginx.conf](nginx.conf) as `/etc/nginx/conf.d/default.conf` and mount the build at `/usr/share/nginx/html`. Put this static server behind an HTTPS gateway. Route the configured API prefix to the API first, then forward frontend traffic to Nginx. The example reserves `/api`. Adjust the exclusion if using a custom prefix. Avoid logging callback query strings at either layer.
4. Keep the hosting routes aligned with [paths.ts](src/shared/auth/paths.ts). Direct requests to `/features` and `/app/orders` should return 200 with distinct metadata. The latter must be `noindex` and require sign-in. Unknown paths should return 404 with the recovery screen. Missing asset and API paths must never return the SPA. Indexing directives do not enforce access control.

Run `npm run check` and `npm run test:e2e` for the public content, metadata, navigation, network isolation, keyboard, reflow and contrast regressions. The [browser tests](e2e/public.spec.ts) run against isolated Vite configurations. After building, run `npm run test:preview` to check the actual static documents and HTTP status codes.

Use path parameters for store and resource identity. Use search parameters for shareable, non-sensitive filters, sort, and report bounds. Validate those values on entry and omit defaults consistently. Keep page cursors in query pagination state. Treat `nextCursor` as opaque and repeat the original filters, scope, sort, and limit on subsequent calls. Reset pages when those options change. Keep ephemeral UI state in components. Use a reducer for the cart with one active store at a time and an explicit discard decision before changing stores with a dirty cart. [API pagination](../docs/api-contract.md#pagination-filtering-and-sorting)

## API and server state

Use one fetch transport that accepts a method, relative API path, query values, an optional body and abort signal, and an endpoint-specific decoder. Build paths and search parameters with encoded segments and `URLSearchParams`. Attach the current API access token only to same-origin `/api/v1` requests. Set `Content-Type` for JSON bodies, handle `204` without parsing, and return relevant headers alongside typed data, including `Location`, `Idempotency-Replayed`, `Retry-After`, and `X-Correlation-ID`. Accept response bodies as `unknown` and check the fields each feature uses. Normalize unexpected media types or malformed success bodies to a response error. The transport classifies failures and leaves retry policy to the operation. [Transport conventions](../docs/api-contract.md#transport-and-data-conventions)

TanStack Query owns server state. Use one in-memory query client for the signed-in session, with feature key factories. Keys include the account, resource, store or canonical sorted store set, and all options that affect the result. For example, a sales key includes both UTC bounds and a top-products key also includes the limit. Pass the query's abort signal to fetch. On a scope change, cancel outgoing scoped reads and render only data for the new key. On logout or account change, cancel queries and dispose of their cache and drafts. Ignore late mutation responses from the previous session. Keep protected data out of persistent query caches and service-worker caches. [Query cancellation](https://tanstack.com/query/latest/docs/framework/react/guides/query-cancellation)

- Start with `staleTime: 0` for the session profile, stock, orders, and analytics, and 30 seconds for catalog reads. The workspace revalidates stale reads on mount. Users can retry failed reads once the browser reconnects.
- Allow at most one automatic retry for an idempotent read after a transient network failure or a retryable server response. Honor `Retry-After` before retrying; offer a manual retry if the delay exceeds the interactive wait budget. Disable automatic mutation retries.
- Use committed mutation responses to populate detail views and invalidate affected list and summary keys. Order commands invalidate order history, store inventory and replenishment, and reports that include the affected store. A product edit invalidates catalog queries for that product and affected lists across stores. Re-fetch grants and clear affected scoped data after access changes or denials.
- Use committed status for order and inventory screens. A countdown can indicate that an expiry deadline has passed. Refresh the order at that point and use the returned state to update stock and status. The sales APIs read committed records immediately per query. Browser query caching and Redis-cached catalog labels can add display lag. [Analytics consistency](../docs/sales-analytics.md#read-consistency) · [Order lifecycle](../docs/api-contract.md#orders)

### Money and dates

Decode money-bearing responses directly from the response text with `lossless-json`. Keep USD values as canonical decimal strings in view models and the query cache. Convert to integer cents with `bigint` for arithmetic and preserve the original cents in display formatting. For price inputs, validate the decimal text and serialize an exact JSON numeric token where the API expects a number. Use safe-integer checks before mapping quantities and counts into JavaScript numbers for display and charts.

Use half-open report ranges. Send sales and top-products bounds as UTC timestamps and render daily-order `YYYY-MM-DD` values as calendar labels. Daily counts are grouped by UTC creation date and current status. Use confirmation-window sales endpoints for completed sales. [Analytics frontend contract](../docs/sales-analytics.md#frontend-contract)

## Forms and commands

Use native labeled forms with browser input hints plus pure TypeScript validators for required fields, identifiers, numeric ranges, date bounds, and cross-field rules. Maintain values as strings until validation, and construct typed request DTOs at submit time. Give cart lines stable local IDs so server paths such as `items[1].quantity` can be mapped back to the submitted line even if it moved. Keep inline messages and a form-level summary. The API decides whether the action is authorized and valid at commit time.

Disable duplicate submissions while a command is pending. On order creation, generate a key with `crypto.randomUUID()` and capture the normalized store and cart for that intent. Reuse the key and identical payload after a timeout, ambiguous failure, or reauthentication of the same account. An edit is a new intent once the previous submission has been resolved. Handle both `201` and replay `200` as success, using the returned order's current status. Before sending, record the key and a fingerprint of the account, store, and normalized cart in tab-scoped session storage. Keep cart contents out of the record. On reload, require the user to re-enter the exact cart and verify the fingerprint before retrying. Clear the record once the intent resolves. If recovery information is missing or the cart differs, reconcile the order list before offering another submit. [Idempotency contract](../docs/api-contract.md#idempotency-and-correlation-headers)

After an ambiguous confirm or cancel, read current order state before offering to repeat that same action. After an ambiguous stock adjustment, reconcile movement history before another attempt. Keep form inputs for correctable errors and refresh authoritative state after conflicts. [Order commands](../docs/api-contract.md#orders) · [Inventory adjustments](../docs/api-contract.md#inventory-adjustments)

## Authentication and store access

The browser sends users to Keycloak or Auth0 for Authorization Code with PKCE `S256`, state, and nonce. RetailFlow keeps tokens in memory and uses tab-scoped session storage for the short-lived redirect transaction. The callback removes its parameters from the address bar before token exchange and restores an allowlisted workspace path after the account check. A reload or a new tab requires another authorization round trip. The provider can reuse its existing single sign-on session. [RetailFlow OIDC settings](../docs/oidc-authentication.md#environment-settings) · [Auth0 token storage](https://auth0.com/docs/secure/security-guidance/data-security/token-storage) · [Keycloak token storage](https://www.keycloak.org/securing-apps/javascript-adapter)

The workspace gate waits for `GET /users/me` before mounting protected routes. An API `401` or access-token expiry clears the local session and offers sign-in again. A foreground account `403` triggers one bodyless `POST /users/onboarding` to resolve invitation status. A second `403` displays Access denied. Verification, profile completion, pending approval and missing store access each have dedicated guidance. Settings lists effective roles and links to Keycloak for profile and password changes. The provider handles password recovery. An unavailable account service offers retry or sign-out. Sign-out clears local authentication before requesting provider sign-out and reports when that step cannot be confirmed. Outside the current tab, issued credentials remain subject to API revocation and expiry. [Permissions matrix](../docs/authorization.md#permissions-matrix) · [Sign-out configuration](../docs/oidc-authentication.md#browser-sign-in-and-api-validation)

## Error, loading, and UI conventions

The API client uses the HTTP status and recognized Problem Details codes. It accepts bounded field messages and public detail text for recognized validation errors and conflicts. Unexpected responses use local messages. Support references are shown only when they are valid UUIDs.

Successful commands use a dismissible, politely announced notification. Failed submissions stay in the form or dialog so users can correct fields without losing their draft. Forms link field errors to their controls and move focus to the first invalid field or the summary as appropriate.

The browser shows an offline banner when it reports a lost connection. Read retries are disabled while offline or already in progress. The transport can retry a transient GET once within its wait budget. Writes are never retried automatically. Repeating an ambiguous order submission uses the original idempotency key and payload. If the API returns a session-expired response or the access token expires, sign-in preserves the safe workspace return path, including when the sign-in screen is reloaded.

| State | UI behavior |
| --- | --- |
| Initial load | Keep the shell navigable and show a labeled skeleton or progress state for the loading region. |
| Background refresh | Keep same-scope data visible with a quiet refresh indicator. If refresh fails transiently, mark the data stale and offer retry. Remove protected data on access denial. |
| Empty success | Distinguish no assigned stores, no filter matches, and valid zero data. |
| `400` | Map validation errors to inputs and show unmapped errors in the form summary. For `invalid-cursor`, reset to the first page and retain filters. |
| `401` | Pause protected requests and ask the user to sign in again through a single recovery flow. Let the user explicitly recover interrupted commands. |
| `403` / `404` | Show access denied or resource unavailable according to the status. Avoid revealing whether an out-of-scope resource exists. |
| `409` | Explain the conflict using the stable code, refresh affected data, and preserve inputs when the user can correct them. An idempotency conflict requires reconciling the original intent. |
| Network / `429` / `5xx` | Offer a scoped read retry. Honor `Retry-After` for automatic retries within the wait budget. Distinguish a read error from a write whose outcome is unknown. A cancelled read produces no error notice. |

Use semantic HTML and CSS Modules with shared spacing, type, color, and focus tokens. Start with a small set of shared primitives for buttons, field layout, notices, dialogs, and state displays. Put domain tables and forms in features. Use visible labels, keyboard navigation, linked field errors, focus restoration for dialogs, and live announcements for meaningful status changes. Use sortable tables only where the API supports the ordering, and keep an accessible tabular view when adding charts. [Problem Details contract](../docs/api-contract.md#problemdetails-and-status-codes)

## Development and verification

Use trusted local HTTPS for the registered browser sign-in flow. In production, serve the build from the same public origin as the API proxy. Route API paths before the SPA fallback so direct links, the OIDC callback, and the signed-out page load the SPA. [Local configuration](../docs/local-configuration.md) · [Vite proxy](https://vite.dev/config/server-options.html#server-proxy)

Run `npm run check`, `npm run build` and both [Playwright suites](#isolated-playwright-tests) before release. The isolated stack covers MFA sign-in, product creation, receipts, order transitions, analytics and denied writes. Invitation delivery, role administration and background RabbitMQ processing require separate checks. [Release checks](../docs/architecture.md#deployment-and-verification)
