# Checkpoint I+ · Frontend and authentication audit

## I+01 · Baseline at 4074d0c

The public root had no landing page. [main.tsx](../../frontend/src/main.tsx) mounted React StrictMode and [App.tsx](../../frontend/src/app/App.tsx) created a single React Router browser router. Only `/sign-in`, `/auth/callback` and `/signed-out` were outside the pathless `RequireSession` parent. Its children mounted [AppShell](../../frontend/src/app/AppShell.tsx), a session-local query client, toasts, a store selector and the feature outlets. The index was Overview. Stores and store details, Products, Inventory and movements, Orders, creation and details, Analytics and the wildcard all inherited the same guard.

### Why visitors saw a login screen

1. [AuthRoutes.tsx](../../frontend/src/app/AuthRoutes.tsx) sent anonymous and expired visitors to the local sign-in screen before rendering an outlet. That included a visit to `/` or a nonexistent path. The provider redirect required an explicit button click.
2. The router imported [session.ts](../../frontend/src/shared/auth/session.ts) eagerly. This module implements an external store consumed through `useSyncExternalStore`. It reads the environment and constructs the OIDC manager at module evaluation. A missing config, insecure context or storage failure leaves the session unconfigured. The guard then replaced the entire page with the unavailable message.
3. [vite.config.ts](../../frontend/vite.config.ts) also validated OIDC during startup and build. A partial or malformed configuration could stop Vite before React ran. A correctly configured but unreachable provider is a different case. Discovery runs during sign-in, callback and logout. An outage prevents authentication and therefore access to every route behind the old guard.
4. The old development sample mode also passed the guard. It used fictional data when explicitly enabled without OIDC. This was unsuitable as a public route or a way to enter the authenticated application.

## Authentication and authorization boundaries

- [Environment parsing](../../frontend/src/shared/config/environment.ts) supports local Keycloak and Auth0. The SPA is a public client using authorization code with PKCE, state and a nonce. Redirects use the current origin with fixed callback and logout paths. The SDK stores temporary transaction state in session storage and user tokens in memory. Reload requires a fresh sign-in.
- The callback removes protocol parameters, verifies the provider and identity, then calls `GET /api/v1/users/me`. Only an accepted account may mount the live shell. Account refusal, verification failure and expiration have different UI states. Expiry or a 401 clears access. Sign-out clears local state before provider logout, even when logout fails.
- The [typed API client](../../frontend/src/shared/api/client.ts) and [transport](../../frontend/src/shared/api/transport.ts) require an access token, use same-origin requests, decode responses and support cancellation. Only eligible reads retry automatically. The [store directory hook](../../frontend/src/features/stores/useAccessibleStores.ts) loads server-authorized stores. URL parameters are selections, never grants.
- [JWT validation](../../src/RetailFlow.Api/Authentication/ApiAuthentication.cs) requires HTTPS discovery, exact issuer and audience, RS256 signature, lifetime, subject and issue time. [Application authorization](../../src/RetailFlow.Api/Authentication/ApplicationAuthorization.cs) resolves current access by issuer and subject through [PostgreSQL](../../src/RetailFlow.Infrastructure/Persistence/ApplicationAccessResolver.cs). Every selected store must qualify. Viewer, Staff Associate and Staff Manager are membership roles. Global Admin requires verified MFA. Inventory adjustments and order writes still require corresponding store permissions. See the [matrix](../authorization.md).
- The provider owns passwords and MFA. Phase 4 adds [controlled invitations](registration-design.md) alongside administrative provisioning. The registration page explains the process without accepting credentials or granting access. See [OIDC configuration](../oidc-authentication.md).

## I+02–I+04 · Design and reuse

Keep one router, lazy feature modules, the existing guarded shell, session store, API client, error states, design tokens and Radix dialog. Separate public navigation from all business hooks. Initialize the session only on identity and workspace routes. Validate OIDC at that boundary and keep the live workspace closed on errors. Protect only recognized application routes, canonicalize old deep links and restrict login destinations to known internal workspace paths. Keep the public demo independent of the internal development fixtures.

Existing coverage includes [return-path tests](../../frontend/src/shared/auth/returnPath.test.ts), [OIDC and API browser scenarios](../../frontend/e2e/auth.spec.ts), [workspace navigation](../../frontend/e2e/app.spec.ts), [accessibility](../../frontend/e2e/accessibility.spec.ts), [live sign-in](../../frontend/scripts/smoke-local-auth.cjs), [JWT tests](../../tests/RetailFlow.IntegrationTests/JwtAuthenticationTests.cs) and [role tests](../../tests/RetailFlow.IntegrationTests/AccessPolicyTests.cs). Extend these with public navigation, unavailable identity, anonymous isolation, invalid URLs and redirects.

## Implemented route contract

| Routes | Access and behavior |
| --- | --- |
| `/`, `/features`, `/architecture` | Anonymous content. [PublicLayout](../../frontend/src/app/public/PublicLayout.tsx) supplies navigation, mobile drawer, keyboard focus, skip link, footer and actions. The home illustration is labeled sample data. |
| `/demo`, `/register` | Phase 3 replaced the reservation simulator with the [read-only demo](demo-architecture.md) and five detail routes. Registration explains account provisioning. Neither accesses the business API. |
| `/login`, `/auth/callback`, `/signed-out` | Lazy authentication routes. Sign-in can explain missing configuration or a discovery failure without blocking the site's other pages. Provider redirect URIs are unchanged. |
| `/app`, `/app/stores`, `/app/products`, `/app/inventory`, `/app/orders`, `/app/analytics` | Live session and accepted account required before mounting the workspace. The same guard covers store and order details, new orders and movement history. |
| `/app/settings` | Read-only [account and membership summary](../../frontend/src/app/SettingsPage.tsx) and logout, reached through the user menu. |
| `/sample` and its six primary views | Existing fixture workspace, only for explicit Vite development demo mode without a configured provider. A sample session cannot pass the `/app` guard. |
| Unmatched paths and malformed detail IDs | Public 404 view. Route names are case-sensitive. Both the React page boundary and Vite use the same path rules so a request such as `/FEATURES` displays the 404 page. Valid IDs still require authorization and resource lookup. Deployed static hosts must implement their own status-aware SPA fallback. |

The [path allowlist](../../frontend/src/shared/auth/paths.ts) maps old feature links to their equivalents under `/app`. The old `/overview` and `/sign-in` links resolve to `/app` and `/login`. The root now always serves Home, including for old root bookmarks with a store query. Update those bookmarks to `/app?store=…`. [Return-path validation](../../frontend/src/shared/auth/returnPath.ts) removes OIDC parameters, drops unsafe fragments and defaults to `/app` for external, invalid, callback or recursive login destinations. It runs before starting login and again on callback restoration.

## Phase 1 verification

- `npm.cmd run check` passed ESLint, Prettier, strict TypeScript and 127 Vitest tests, including [public component tests](../../frontend/src/app/public/PublicLayout.test.tsx). `npm.cmd run build` produced the production bundle.
- `npm.cmd run test:e2e -- --reporter=dot` passed 69 Chromium tests. [Public route tests](../../frontend/e2e/public.spec.ts) check anonymous access, network isolation, 404 statuses, keyboard use and reflow at 320, 768 and 1440 pixels. The configured provider fixture covers failed discovery, blocked storage, authorization denial, expiry, login restoration, malicious return targets, access to Settings and logout.
- The desktop skip-link and mobile focus tests passed four consecutive runs after correcting focus timing at drawer close. Automated accessibility checks do not replace manual assistive technology testing.
- A separate production preview and a Vite instance with incomplete issuer settings returned 200 for public content and 404 for unknown paths. Public content loaded without the session module or business requests. Protected Settings fell back to the unavailable login screen.
- The live [Keycloak smoke test](../local-sign-in.md#verify-the-running-stack) verified the callback, six primary screens, backend 401 and 403 responses, resource concealment and logout. The focused .NET integration run passed 30 JWT, role, membership, MFA, revocation and store-scope cases. No backend authorization code changed.
