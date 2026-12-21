# Checkpoint I+ GitHub publication report

## Source publication

[RetailFlow](https://github.com/19nAm11/RetailFlow) is public. [PR #1](https://github.com/19nAm11/RetailFlow/pull/1) previously published I+01–I+04 at `5c8671f00c38b222395f3ff2f01c7c3fde007e37`. [PR #2](https://github.com/19nAm11/RetailFlow/pull/2) merged the remaining work from `codex/checkpoint-i-plus-publication` into `main` with all five commits intact.

**Verified remote source SHA** [`a78626d334775aeb7512342d677dd8d856a54214`](https://github.com/19nAm11/RetailFlow/commit/a78626d334775aeb7512342d677dd8d856a54214). After fetching, the merge tree matched the reviewed PR head exactly. All 84 expected paths were present. Local `main`, `origin/main` and the remote branch agreed. This records source publication only.

The [complete file list and diff](https://github.com/19nAm11/RetailFlow/compare/5c8671f00c38b222395f3ff2f01c7c3fde007e37...a78626d334775aeb7512342d677dd8d856a54214) covers 33 additions and 51 modifications. Each commit below links to its file-level changes.

| Commit | Change | Added | Modified |
| --- | --- | ---: | ---: |
| [`85e000bbc94297b81f6b07257ededd16829fdc87`](https://github.com/19nAm11/RetailFlow/commit/85e000bbc94297b81f6b07257ededd16829fdc87) | provision verified Keycloak invitees with pending store access | 6 | 22 |
| [`cd62a2a37b4245365814c606e96c04c4ecead4a9`](https://github.com/19nAm11/RetailFlow/commit/cd62a2a37b4245365814c606e96c04c4ecead4a9) | derive stock and confirmed sales from deterministic retail fixtures | 3 | 0 |
| [`80ea696545b78e7d4f84f55460e3717b6e5503e0`](https://github.com/19nAm11/RetailFlow/commit/80ea696545b78e7d4f84f55460e3717b6e5503e0) | publish the product site and six read-only demo views | 19 | 12 |
| [`39dff99392d22187e57f8cb1594a0d8d6dfe933b`](https://github.com/19nAm11/RetailFlow/commit/39dff99392d22187e57f8cb1594a0d8d6dfe933b) | guide invited users through access checks and account settings | 2 | 11 |
| [`b5c5c7ab507884997a9cc08e18cc305527624bea`](https://github.com/19nAm11/RetailFlow/commit/b5c5c7ab507884997a9cc08e18cc305527624bea) | record Checkpoint I+ security, accessibility and acceptance evidence | 3 | 6 |

## Published behavior

- [Public site](../../frontend/src/app/public/) includes the landing page, Features, Architecture, product preview, registration guidance, responsive navigation and a missing-page view. Public rendering is independent of provider initialization.
- [Demo](../../frontend/src/app/public/demo/) covers the dashboard, stores, products, inventory, orders and analytics. The read-only snapshot has five fictional stores, 100 products and 500 stock balances. Browser tests check network isolation. Fixture tests reconcile balances and confirmed sales.
- [Registration and onboarding](registration-design.md) use an administrator invitation, provider-hosted verification and profile setup. The [user endpoints](../../src/RetailFlow.Api/Users/UserEndpoints.cs) resolve validated identity and pending access. First login grants neither Admin nor store access. The [protected routes](../../frontend/src/app/AuthRoutes.tsx) and settings display account state. The API enforces permissions.
- The [security audit](security-audit.md), [acceptance matrix](final-acceptance.md) and [setup guide](../../README.md) describe configuration, failure paths and coverage boundaries.

## Verification

| Gate | Evidence |
| --- | --- |
| Local frontend | Clean npm install, ESLint, Prettier, strict TypeScript and production build passed. 143 Vitest tests, 86 Chromium Playwright tests and 21 production preview checks passed. |
| Local identity | Keycloak, Mailpit, the API and PostgreSQL passed the manager and invitation smoke flows. These covered hosted setup, recovery, pending access, denied privileged requests, allowed and denied store reads, protected pages and logout. Browser failure scenarios also use simulated services. |
| Local backend | Locked restore, formatting and Release build passed with zero build warnings or errors. TRX counters showed 486 integration and 96 unit tests passed with no failures or skips. Coverage includes authorization, catalog, inventory, orders, idempotency, expiration, messaging and analytics. |
| Reservation burst | All 500 requests completed against 100 units. 100 returned 201 and 400 returned 409 for insufficient stock. PostgreSQL showed 100 on hand, 100 reserved, zero available, 100 matching orders, reservations and outbox records, zero duplicate keys and zero overselling. |
| GitHub Actions | [PR #2 CI](https://github.com/19nAm11/RetailFlow/actions/runs/50697182076) passed for `b5c5c7a` before merge. The [workflow](../../.github/workflows/ci.yml) runs locked .NET restore, formatting, Release build and tests on Ubuntu. Frontend and live provider results above were collected locally. |

The four local test suites total **811 passing tests**. Preview checks and live smoke flows are additional. See [backend evidence](backend-regression.md) for the earlier regression runs.

## Security and operations

Redacted Gitleaks 8.30.1 scans of reachable history, tracked and untracked candidates and each staged group reported no findings. A separate review checked configuration templates, ignored paths, credential patterns and the publication file list. Local private configuration, generated dependencies, test output, logs and an unrelated untracked file were excluded. These checks found no confirmed secrets. They cannot prove absence of all sensitive information.

The npm and NuGet dependency checks reported no known vulnerable packages. The workstation shared .NET runtime was 10.0.15. Upgrade it to a supported patched release before deployment, at least 10.0.16 for [the Microsoft advisory](https://github.com/advisories/GHSA-jhxf-6qff-p2jg). The runtime is external to this source publication.

Apply the pending-access migration before enabling invitation provisioning. Follow the [local guide](../local-sign-in.md) for development identities. MFA approval was tested with isolated authorization and database tests. Live MFA elevation, hosted identity and SMTP, production ingress and screen-reader speech output remain unverified.

**Recommended next milestone** is staging readiness. Verify the patched runtime, hosted invitation and MFA lifecycle, mail delivery, operational controls and assistive technology. No deployment or next milestone is part of this publication.

## Report revision

This report and links from the documentation index, project status and acceptance matrix follow the source merge on `codex/checkpoint-i-plus-publication-report`. The [report history](https://github.com/19nAm11/RetailFlow/commits/main/docs/checkpoint-i-plus/github-publication-report.md) identifies the report commit. GitHub assigns its merge SHA after this file is committed. The [report pull request](https://github.com/19nAm11/RetailFlow/pulls?q=is%3Apr+head%3Acodex%2Fcheckpoint-i-plus-publication-report) records that subsequent merge and its CI result.
