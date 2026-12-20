# Phase 3 demo acceptance

**Passed locally for I+10–I+14.** Open [Live Demo](https://localhost:5173/demo) on the configured local HTTPS server, or use the URL printed by Vite. The six pages use the [anonymous demo architecture](demo-architecture.md). No sign-in, backend service, development fixture flag or database seed is required.

## Expected snapshot

The fictional period runs from June 1 through June 14, 2026 at 18:00 UTC. These figures describe the fixtures only.

| Measure | All stores |
| --- | ---: |
| Stores | 5 |
| Catalog products | 100 (95 active) |
| Store and product balances | 500 |
| On hand | 17,551 |
| Reserved units | 55 |
| Available units | 17,496 |
| Low-stock alerts | 59, including 8 with zero available |
| Orders | 505 |
| Confirmed | 354 |
| Reserved | 10 |
| Cancelled | 71 |
| Expired | 70 |
| Confirmed sales | $67,014.65 |

The [dataset tests](../../frontend/src/app/public/demo/fixtures.test.ts) rebuild amounts from item quantities and creation prices. They compare every store, UTC day and top-five ranking against the read model. An additional chronological check found six balances where a temporary hold could have exceeded an earlier balance. The generator now covers peak simultaneous demand. Tests check the stock bound at every reservation as well as the ending balances.

## Acceptance evidence

| Requirement | Verification |
| --- | --- |
| 1. Anonymous entry | Every demo URL opens directly with the Demo Environment badge, read-only disclosure and Sign Up link to the provisioning guide. |
| 2. Identity provider outage | The [configured OIDC test](../../frontend/e2e/auth.spec.ts) aborts discovery, attempts sign-in, then visits all demo pages without further discovery. The unconfigured provider suite also passes. |
| 3. No business API calls | The [demo browser suite](../../frontend/e2e/demo.spec.ts) monitors requests throughout filtering, navigation and dialog interactions. It rejects API paths, non-GET requests, fetch/XHR, external origins, authentication modules and credential headers. |
| 4. No database writes | The demo has no database or API adapter. A standalone Nginx instance served the built frontend with no API proxy. The browser loaded all screens with static asset requests only. |
| 5–6. No real orders or stock changes | There are no business forms or mutation actions. All four order states open inspection-only dialogs. The order creation URL under the demo returns 404. The underlying fixture graph is frozen. |
| 7. No privileged credentials | Fresh browser contexts had no cookies, local storage, session storage, Authorization headers or identity traffic. Redacted Gitleaks scans of the demo source and generated demo JavaScript found no leaks. |
| 8. Fictional data | The generator uses fixed names, IDs, cents and UTC timestamps. Repeated generation produced identical records. No customer data enters the model. |
| 9. Analytics | Browser checks cover aggregate and scoped totals, confirmed counts and units, the daily table and top products. Dataset checks reconcile order statuses, price changes and inventory. |
| 10. Store scope | Changing stores updates the dashboard, inventory, orders and analytics. Scoped navigation and refresh retain the selected store. Unrecognized store IDs fall back to all fictional locations. |
| 11. Search and filtering | Store name, SKU, order ID, product activity, order status, low stock, pagination reset and empty results are covered. Order RF-10001 retains the $22.50 historical price for RF-0001. The current catalog price is $24.00. |
| 12. Direct routes | [Built preview tests](../../frontend/scripts/check-preview.mjs) and Nginx returned 200 for the six routes. Mixed-case and unsupported child paths returned 404. |
| 13. Mobile layout | [Public route checks](../../frontend/e2e/public.spec.ts) verify page width at 320, 768 and 1440 pixels and run automated accessibility scans at 320 and 1440. Wide tables scroll inside their labeled region. |
| 14. Keyboard access | Tests cover Enter navigation, destination heading focus, opening details, Escape and focus return, Space on daily figures, and arrow-key table scrolling at 375 pixels. |

## Reproduce

Use Node.js 24 and installed Playwright Chromium. From the repository root with frontend dependencies installed, run

```sh
cd frontend
npm run check
npm run build
npm run test:preview
npm run test:e2e -- --reporter=dot
```

The complete local run passed lint, formatting, strict TypeScript, 140 Vitest tests, the production build, 21 preview route checks and 76 Playwright tests. These counts include existing frontend regressions.

For an independent hosting check, mount the build and [Nginx configuration](../../frontend/nginx.conf) as described in the [hosting guide](../../frontend/README.md#public-site-and-static-hosting). In a clean browser, inspect the network while opening each demo URL, selecting Lakeside Plaza, filtering reserved orders, opening details and visiting `/demo/Orders` and `/demo/orders/new`. The local Chromium run recorded 8 documents, 22 scripts and 15 stylesheets. No prohibited request was observed. Resource counts can change with bundling and caching. In development, Vite also serves local TypeScript modules under `/src/shared/api/` as scripts.

## Limits

These checks establish the absence of a client write path in the reviewed build. They do not monitor a production database or prove what an unrelated client can do. An existing signed-in browser may retain its independent staff session. Demo pages do not read that session. Browser automation covered Chromium and automated accessibility rules. Physical device and assistive technology testing remain separate. No production deployment was performed.
