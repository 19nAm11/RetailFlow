# RetailFlow Checkpoint I+ acceptance

**PASS for local Checkpoint I+.** All required local gates passed. The [GitHub publication report](github-publication-report.md) verifies the source merge at `a78626d` and records CI separately from these local checks.

Review date 2026-12-20. Scope is the local working tree based on `main` at `5c8671f`, including the public website, demo and enrollment work submitted for publication. This review compares the implementation with its tests and runtime results. Local execution does not establish the state of a remote deployment.

## Evidence and method

- **Public** covers [public browser tests](../../frontend/e2e/public.spec.ts), [component tests](../../frontend/src/app/public/PublicLayout.test.tsx) and [production preview checks](../../frontend/scripts/check-preview.mjs).
- **Demo** covers [network and interaction tests](../../frontend/e2e/demo.spec.ts), [fixture reconciliation](../../frontend/src/app/public/demo/fixtures.test.ts) and the [snapshot report](demo-acceptance.md).
- **Auth** covers [the Chromium suite](../../frontend/e2e/auth.spec.ts), [return path tests](../../frontend/src/shared/auth/returnPath.test.ts), [realm tests](../../frontend/src/shared/auth/realm.test.ts) and [the security review](security-audit.md). Synthetic browser tests intercept OIDC and API traffic. Their Vite modes disable the live API proxy.
- **Live** covers the [invitation](../../frontend/scripts/smoke-local-invitation.cjs) and [manager](../../frontend/scripts/smoke-local-auth.cjs) checks against HTTPS Vite, local Keycloak, Mailpit, the real API and PostgreSQL. A disposable invitee remained pending with no store grants. The existing fictional manager demonstrated approved access.
- **API** covers [production endpoint policies](../../tests/RetailFlow.IntegrationTests/HealthAndOpenApiTests.cs), [role and anonymous write tests](../../tests/RetailFlow.IntegrationTests/AccessPolicyTests.cs), [JWT validation](../../tests/RetailFlow.IntegrationTests/JwtAuthenticationTests.cs), [provisioning](../../tests/RetailFlow.IntegrationTests/UserProvisioningTests.cs), [schema and access](../../tests/RetailFlow.IntegrationTests/ApplicationAccessPersistenceTests.cs) and [backend regression output](backend-regression.md).
- **UI** covers [accessibility tests](../../frontend/e2e/accessibility.spec.ts), responsive and keyboard assertions in Public, Demo and Auth, and the [review of fixes](../../frontend/ACCESSIBILITY.md).

## Requirements traceability

PASS requires executed evidence for the stated scope. FAIL indicates an unmet requirement. PARTIAL identifies a narrower verification boundary. NOT TESTED indicates a missing exercise. NOT APPLICABLE identifies excluded work. Supplemental rows below distinguish coverage limits from the required local acceptance criteria.

| Requirement | Status | Evidence |
| --- | --- | --- |
| I+01 Route and authentication audit | PASS | [Audit](frontend-auth-audit.md) identifies the original global gate. Auth tests exercise the revised boundary with discovery blocked. |
| I+02 Anonymous routing and protected deep links | PASS | Auth checks all protected entry points before business requests, safe legacy restoration, external targets, recursive login and session expiry. Public and preview tests verify 404s. |
| I+03 Public layout and navigation | PASS | Public checks the main landmark, skip link, mobile drawer dismissal and destination focus. |
| I+04 Routing regression and IdP independence | PASS | Public opens ten anonymous content routes with zero business or identity requests. Auth separately fails discovery then browses the demo. |
| I+05 Anonymous landing page | PASS | Public confirms HTTP 200, hero heading, public calls to action and product highlights. |
| I+06 Anonymous features page | PASS | Public confirms HTTP 200 and all feature examples with a demo link. |
| I+07 Anonymous architecture page | PASS | Public confirms HTTP 200, transaction and delivery diagrams and repository link. API tests corroborate transactional rollback and broker recovery. |
| I+08 Interactive homepage preview | PASS | Public changes stores and preview screens, checks fictional data and chart labels and observes no business traffic. |
| I+09 Metadata, responsive pages and fallback | PASS | Preview checks 21 paths, status, indexing, Open Graph title and query exclusion. Public checks layout at 320, 768 and 1440 CSS pixels. |
| I+10 Isolated demo reader | PASS | [Architecture](demo-architecture.md), Demo network interception and lint import restrictions. No login, API client or privileged identity required. |
| I+11 Deterministic fictional business data | PASS | Demo reconciles five stores, 100 products, 500 balances, 354 confirmed orders, USD 67,014.65 in sales, 55 units reserved and 17,496 available. Tests validate historical prices and lifecycle quantities. |
| I+12 Dashboard and store filtering | PASS | Demo verifies scoped metrics, ten active reservations across stores, recent activity, daily figures and top products against fixtures. |
| I+13 Five detail routes | PASS | Demo covers store details, SKU search and inactive products, inventory and low-stock filters, order status and prices, and analytics. |
| I+14 Read-only demo, no access to protected business data | PASS | Demo intercepts all requested resources during direct navigation and interactions, rejects non-GET, API, fetch, credential and external requests. API separately challenges anonymous requests with a demo referrer. |
| I+15 Registration model | PASS | [Design](registration-design.md) compares three models. Auth realm tests verify registration is disabled and the invitation group is not a default grant. |
| I+16 Public registration | PASS | Public confirms instructions, sign-in link and absence of credential inputs. Auth navigates from demo Sign Up through enrollment. |
| I+17 Provider registration, verification, recovery and safe redirects | PASS | Live completed the email actions and password reset, checked PKCE, and observed 400 for an unregistered callback. Realm tests check exact origins and redirects. |
| I+18 Validated identity, uniqueness and privilege boundaries | PASS | API rejects supplied roles, store grants, wrong group/client and disabled subjects. Eight concurrent first logins produce one unprivileged pending user. Upgrade preserves old users and downgrade refuses outstanding approvals. |
| I+19 Welcome, profile, pending, missing store and approved access | PASS | Live reached pending with stores and admin directory both 403. Auth covers incomplete profile, missing verification, no store and approval recheck. API verifies an MFA-authorized viewer grant, cross-store denial and revocation. |
| I+20 Login, logout, session and settings | PASS | Live opened the approved workspace, settings and provider account console, then signed out. Auth tests wrong nonce, unsolicited callback, invalid session, expiration, provider outage and logout failure. |
| I+21 Anonymous business reads, order creation and inventory writes | PASS | API enumerates mapped business endpoints and verifies 401. PostgreSQL retained 10 available and zero holds, orders, movements or outbox records after anonymous writes. See [findings](security-audit.md). |
| I+21 Role permissions and isolation | PASS | API tests exercise Viewer, Associate, Manager and MFA Admin, revoked memberships and mixed-store requests. Live manager saw the authorized catalog and received 403 on the other store, admin catalog and mixed-scope analytics. |
| I+22 Browser journeys and failures | PASS | Auth rejects client and provider attempts to elevate a viewer, handles 401, 403, 429, 503, invalid nonce, aborted requests and expired sessions. A disconnected onboarding write required explicit retry. |
| I+23 Inventory and order correctness | PASS | [Burst evidence](backend-regression.md) records 500 responses, 100 accepted, 400 insufficient stock, zero unexpected outcomes and zero oversold. SQL matched all 100 accepted orders to their related records. |
| I+23 Processing reliability | PASS | API suite includes multi-item rollback, replay, confirmation and cancellation races, expiry, outbox confirmation loss, duplicate delivery, crash recovery, RabbitMQ consumers and analytics projection tests. |
| I+24 Responsive UI, keyboard, forms, dialogs, tables, charts and feedback | PASS | UI and Auth cover validation, loading, empty, error and retry states. Four new checks failed before correction and passed afterward. Public and Demo check focus, table scrolling and chart alternatives. |
| I+25 Required build, test and documentation gates | PASS | Execution record below, [status](../PROJECT_STATUS.md), [quickstart](../../README.md), and the evidence links above. |

### Supplemental boundaries

| Additional scope | Status | Boundary |
| --- | --- | --- |
| Single live account from invitation through real MFA approval | PARTIAL | The real provider was exercised to pending and separately with an approved manager. The actual approval transaction and a browser recheck were tested independently with isolated identities. No persistent user was granted privileges for QA. |
| Cross-browser and assistive technology certification | PARTIAL | Chromium, Axe, keyboard, viewport and semantic checks only. No physical devices, NVDA, VoiceOver, Firefox or Safari were exercised. |
| Hosted Auth0, external mail, gateway and multi-node recovery | NOT TESTED | Local Keycloak and Mailpit were used. Production TLS, edge controls, provider logging and multi-node broker failover require deployment-specific validation. |
| Self-service organization creation and public password signup | NOT APPLICABLE | Invitation-only single installation. Repository publication is assessed separately from local product acceptance. |

## Execution record

| Final check | Observed result |
| --- | --- |
| .NET formatting and Release build | Clean formatting, zero warnings, zero errors |
| Backend security subset | 55 passed during I+21, included in the integration total |
| Integration / unit | 486 / 96 passed. No skips. The repeat run wrote local TRX files ending in `20261220183239.trx` and `20261220183240.trx` under ignored `TestResults/final-i-plus`. |
| Repeated stock contention | 500 responses, 100 HTTP 201, 400 HTTP 409 insufficient-stock, 0 unexpected, 1,427 ms in the test harness. PostgreSQL reported 100 on hand, 100 reserved, zero available, 100 valid matching rows, zero duplicate keys and zero oversold. The [first run](backend-regression.md) matched these counts. |
| ESLint, Prettier, strict TypeScript and Vite build | Passed |
| Vitest | 143 passed across 14 files |
| Production preview | 21 route checks passed including unindexed private HTML, rejected unknown routes and CORS |
| Playwright Chromium | 86 passed. The earlier I+22 run had 85 before adding the pagination case. |
| Real local browser checks | Invitation, verification, recovery, pending denials, existing manager access, provider profile and logout passed |
| Repository checks | Clean `git diff --check`. Relative file links resolved. Targeted private key, credential and token pattern checks found no matches in changed and untracked files. This does not certify all history or every secret format. |

The final four automated suites total **811 passing tests, zero failures**. Preview and live checks are additional. Counts exclude reruns and overlapping subsets. Earlier regression failures for CORS, parameter cleanup, keyboard focus and signed-out navigation were reproduced and corrected before the final run.

## Changes in I+21–I+25

- Security and test isolation changed `frontend/vite.config.ts`, `src/shared/auth/{session,returnPath}.ts` under the frontend, the return-path tests, preview verifier, `HealthAndOpenApiTests.cs` and `AccessPolicyTests.cs`.
- Browser and UI work changed the auth, demo and public Playwright specs, the local invitation smoke script, `AppShell.tsx`, `AuthRoutes.tsx`, public CSS and demo list pagination.
- The security audit, backend regression report, acceptance matrix, project status, documentation index, repository and frontend READMEs and accessibility guide record the results. Earlier work in the working tree was retained. No business logic, authorization policy or database schema changed during this final phase.

## Reproduction

Use the [local sign-in guide](../local-sign-in.md) to initialize dependencies, run the API and Vite, and use fresh fictional invitations. Keycloak manages profile and password details. Use the existing MFA-protected membership API for an approved store grant. The mailbox is privileged and local only.

```powershell
dotnet format whitespace RetailFlow.slnx --no-restore --verify-no-changes
dotnet build RetailFlow.slnx -c Release --no-restore
dotnet test RetailFlow.slnx -c Release --no-build --no-restore -m:1 --logger 'console;verbosity=detailed' --logger 'trx;LogFilePrefix=final-i-plus' --results-directory .\TestResults\final-i-plus
Set-Location frontend
npm.cmd run check
npm.cmd run build
npm.cmd run test:preview
npm.cmd run test:e2e -- --reporter=dot
node --use-system-ca scripts/smoke-local-auth.cjs
```

Run the [invitation smoke procedure](../local-sign-in.md#invite-a-development-user) once per fresh fictional username. Its setup sends only to the development inbox. Keep ignored environment files and raw diagnostic artifacts private.
