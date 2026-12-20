# Anonymous RetailFlow demo

## Boundary

The six public demo routes sit under the existing public layout. React Router loads the demo bundle on demand. It contains deterministic, typed TypeScript fixtures and synchronous read functions. It has no transport, session adapter, credentials, database connection, server actions or write methods. Browsing works without an identity provider, a running API or a development flag. The browser downloads the site and its assets.

| Route | Read model |
| --- | --- |
| `/demo` | Store-scoped dashboard, recent orders, sales trend and stock health |
| `/demo/stores` | Searchable directory, location summary and links to that store |
| `/demo/products` | Shared catalog, SKU search, current USD prices and active status |
| `/demo/inventory` | Per-store balances, availability, thresholds and alerts |
| `/demo/orders` | Order history with statuses, timestamps and line price snapshots |
| `/demo/analytics` | Confirmed revenue and units, daily sales, product ranking and low stock |

Every screen identifies the demo as fictional and read-only. Sign Up opens the existing account provisioning guide. The demo never creates an account or grants access. The separate development-only `/sample` fixture workspace and authenticated `/app` routes keep their existing guards. A demo path is not a valid staff login destination.

## Data and state

[Fixtures](../../frontend/src/app/public/demo/fixtures.ts) define a frozen snapshot at 18:00 UTC on June 14, 2026. The generator uses fixed tables, sequence numbers and integer arithmetic. Product and store IDs are synthetic and stable. There are no customer records. The entire dataset is public. Never include exports from a real system, even if the UI hides some fields.

The [read model](../../frontend/src/app/public/demo/queries.ts) supplies scoped views and aggregate calculations. Components receive read-only values and use shared display primitives. Only filter, page, navigation and dialog state can change. The optional `store` query parameter must match a fixture ID. Unrecognized values fall back to all stores. The directory and global product catalog always show their full scope.

- Each product has a store balance at each of five locations. Available units equal on hand minus reserved. Only open orders hold stock. An alert is one store and product pair at or below the reorder threshold.
- The generator walks holds and releases in timestamp order to choose opening stock sufficient for peak demand. At the same timestamp a hold precedes a release. Confirmation converts reserved units into sold units without changing availability.
- Order lines retain integer USD cents from the schedule in effect at creation. Confirmed orders reduce on-hand stock. Cancelled and expired orders release their holds without contributing revenue. Active reservations count orders, while reserved inventory counts units.
- Sales cover June 1 through the snapshot, grouped by UTC confirmation day. The chart includes every day. Rank by confirmed units, then sales, then product ID. The catalog counts all products, including inactive entries.
- This is a fixed example. Time does not advance, no background job runs and filters never alter business data. The homepage's compact illustration is separate from this dataset.

## Maintenance

The [ESLint rules](../../frontend/eslint.config.js) flag direct imports of staff features, session and API clients in the demo, along with common network and browser storage globals. These guard against accidental coupling. Browser tests check actual requests across the demo flows.

Keep the [route list](../../frontend/src/shared/auth/paths.ts), [metadata](../../frontend/src/app/public/metadata.ts), [Nginx fallback](../../frontend/nginx.conf) and preview checks in agreement. Verify both Vite and static hosting. Adding a live adapter or a write path would change the trust boundary and requires a separate design. See [acceptance evidence](demo-acceptance.md).
