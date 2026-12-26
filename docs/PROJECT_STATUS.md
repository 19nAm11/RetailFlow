# RetailFlow project status

## Checkpoint M · Docker, cloud deployment and CI/CD (P173–P192)

**PARTIAL · Azure release on hold.** The [December 26 follow-up](checkpoint-m-acceptance-report.md#follow-up-acceptance-review) retains **6 PASS, 12 PARTIAL, 0 FAIL and 2 BLOCKED**. The Checkpoint M source release goes through a feature branch and the required PR quality gate. Azure approval, federation, staging and managed recovery require separate verification. [P183 staging and P189 managed recovery](checkpoint-m-acceptance-report.md#operator-handoff-for-blocked-tasks) document the remaining operator steps.

## Checkpoint K · Security hardening (P150–P160)

Checkpoint K hardens authentication and store scopes, request validation, browser HTTP policy, rate limits, logging privacy, secret scanning and infrastructure identities. The PostgreSQL development pin now uses a separate Alpine volume. The two Critical-rated Bookworm package findings were addressed in the selected image. The [security review](security-review.md) records the remaining module-version scanner match and production release gaps. Existing local databases follow the [logical migration procedure](local-postgresql.md#migrate-an-existing-bookworm-volume).

Local verification on 24 December 2026 passed 1,004 tests across .NET, Vitest, Chromium, the isolated browser stack and Node guards, plus the coverage gates and disposable restore rehearsal. The [Checkpoint K pull request and checks](https://github.com/19nAm11/RetailFlow/pulls?q=is%3Apr+head%3Acodex%2Fcheckpoint-k-security-hardening) track publication of the exact candidate revision. Production security acceptance remains open.

## Checkpoint J · Automated testing and quality assurance

**Published on GitHub.** [PR #4](https://github.com/19nAm11/RetailFlow/pull/4) merged at [`6498e84`](https://github.com/19nAm11/RetailFlow/commit/6498e843c732ca3328afb09370739ecd3ada46ae) on 23 December 2026 UTC after [all three checks passed](https://github.com/19nAm11/RetailFlow/actions/runs/51206606884). The hosted results matched the local suite. The [publication report](checkpoint-j-github-publication-report.md) records the source commits, remote tree verification and remaining release work.

**Local verification passed on 22 December 2026.** The [acceptance report](checkpoint-j-acceptance-report.md) maps P130–P149 to code, execution results and open release criteria. All 936 counted tests passed with zero failures or skips. Across three trials, exactly 100 of 500 requests reserved stock each time. PostgreSQL recorded zero overselling.

The [test strategy](testing-strategy.md), [quality gates](quality-gates.md) and [fault procedures](fault-injection.md) describe ongoing checks. Production acceptance still requires hosted identity and deployment verification, the full timed broker drill and a deployed performance run.

## Checkpoint I+ published on GitHub

[Pull request #1](https://github.com/19nAm11/RetailFlow/pull/1) published I+01–I+04 at `5c8671f`. [Pull request #2](https://github.com/19nAm11/RetailFlow/pull/2) published I+05–I+25 after [CI passed](https://github.com/19nAm11/RetailFlow/actions/runs/50697182076). The verified source merge is [`a78626d`](https://github.com/19nAm11/RetailFlow/commit/a78626d334775aeb7512342d677dd8d856a54214). See the [publication report](checkpoint-i-plus/github-publication-report.md) for the commit list, file comparison, local verification and deployment limitations. The sections below describe each phase at its local acceptance point.

## Checkpoint I+ · Final local acceptance (I+21–I+25)

**PASS locally, 2026-12-20.** The [requirements matrix](checkpoint-i-plus/final-acceptance.md) records the final review of I+01–I+25. The [security audit](checkpoint-i-plus/security-audit.md) covers anonymous API denial, registration controls, store isolation, redirect cleanup and development CORS. The [accessibility guide](../frontend/ACCESSIBILITY.md) records the keyboard focus, pagination and logout fixes.

Both full backend runs passed 486 integration and 96 unit tests. The final frontend run passed 143 Vitest tests and 86 Chromium tests. Release build, lint, formatting, strict TypeScript, production build, 21 preview checks and both local provider smoke flows passed. The [reservation burst](checkpoint-i-plus/backend-regression.md) twice produced 100 reservations, 400 insufficient-stock conflicts and zero overselling from 500 attempts against 100 units.

Registration remains invitation-only. A real local user completed hosted setup and recovery and reached pending approval. An existing manager exercised the authorized workspace. The MFA approval transition was verified in isolated tests. External mail, hosted infrastructure and assistive-technology speech output remain unverified.

## Checkpoint I+ · Phase 4 (I+15–I+20)

Implemented locally. [Controlled registration](checkpoint-i-plus/registration-design.md) uses administrator-issued Keycloak invitations. A verified identity can create only a pending account. An MFA-authorized administrator approves store access through the existing membership API. [Development instructions](local-sign-in.md#invite-a-development-user) cover Mailpit, recovery and live checks.

Local verification passed 483 .NET integration tests, 96 .NET unit tests, 142 frontend tests and 82 Chromium tests, plus formatting, lint, type checks, build and preview checks. The live Keycloak and Mailpit checks covered invitation, profile completion, password recovery, pending denial and logout. The manager check opened Settings and the provider account console. PostgreSQL tests verified the MFA approval transition without granting a real user access.

## Checkpoint I+ · Phase 3 (I+10–I+14)

Implemented and verified locally. The [anonymous demo](checkpoint-i-plus/demo-architecture.md) provides a read-only dashboard, store directory, catalog, inventory, order history and sales analytics. The fictional snapshot replaces the previous reservation simulator. The [acceptance report](checkpoint-i-plus/demo-acceptance.md) records dataset reconciliation, anonymous network checks, direct navigation, accessibility and hosting verification.

## Checkpoint I+ · Phase 2 (I+05–I+09)

Implemented locally. The homepage includes an interactive fictional dashboard with store switching, inventory, order filtering and analytics. The Features and Architecture pages explain the implemented workflows and their limits. Visitors can explore the demo without an account. Live business data remains behind the protected workspace.

The [public site and hosting guide](../frontend/README.md#public-site-and-static-hosting) covers metadata, private-route indexing controls and the Nginx fallback.

Local verification passed ESLint, Prettier, TypeScript, the production build, 131 Vitest tests, 71 Chromium tests and 14 built-site route checks. The browser suite checks reflow at 320, 768 and 1440 pixels and runs automated accessibility checks at the smallest and largest widths. A local HTTPS check loaded all five public content pages without business or identity discovery requests. A temporary Nginx container verified direct links, private metadata, 404 responses and API and asset exclusions.

## Checkpoint I+ · Phase 1 (I+01–I+04)

**Implementation complete.** Published on [`codex/checkpoint-i-plus-phase-1`](https://github.com/19nAm11/RetailFlow/tree/codex/checkpoint-i-plus-phase-1) through [pull request #1](https://github.com/19nAm11/RetailFlow/pull/1) targeting `main`. The [PR checks](https://github.com/19nAm11/RetailFlow/pull/1/checks) show the result for the latest revision. The PR timeline records the merge decision and resulting commit.

| Revision | Scope |
| --- | --- |
| [4074d0c](https://github.com/19nAm11/RetailFlow/commit/4074d0c690eb0092c9fdd58dc0b9ebd85dbc8d0e) | Pre-phase baseline through P129 |
| [aa10793](https://github.com/19nAm11/RetailFlow/commit/aa107937517f0c75c4ab1966853dd9ea0973e0d3) | Public pages, protected workspace, route and authentication regressions |
| [f6630a2](https://github.com/19nAm11/RetailFlow/commit/f6630a262bc9dd5fdb420f030c48366b20cdd316) | Authentication audit, route contract and local setup |
| [c00102f](https://github.com/19nAm11/RetailFlow/commit/c00102f9ffa48601eb170ec0d224d5a46c0ef920) | Publication record and local QA results |

### What changed

The root and public content pages work without an identity provider. The live workspace starts at `/app` and requires a verified account. The public demo uses fictional stock in memory. Administrators still provision accounts. Existing server-side authorization, MFA and store permissions remain in force.

Use the [route and authentication audit](checkpoint-i-plus/frontend-auth-audit.md) for the exact paths and [local sign-in guide](local-sign-in.md) for setup. A static deployment must configure HTTP status handling for unknown paths.

### Verification

| Local check | Result |
| --- | --- |
| ESLint, Prettier, TypeScript and Vite production build | Passed |
| Vitest | 127 passed |
| Chromium browser suite | 69 passed |
| Backend JWT, MFA, account and store authorization regressions | 30 passed |
| Configuration startup tests after the harness fix | 33 passed on each of five consecutive runs |
| Local Keycloak smoke test | Sign-in, protected reads, denial cases and logout passed |
| Publication review | No confirmed secrets or generated dependencies in the Phase 1 changes. Redacted Gitleaks scans passed. |

The [GitHub Actions workflow](../.github/workflows/ci.yml) runs locked restore, formatting, Release build and the .NET tests on pull requests. The frontend results above come from local verification. Merge requires a successful check on the proposed revision and resolution of any security or correctness findings.

Two [CI attempts on the documentation revision](https://github.com/19nAm11/RetailFlow/actions/runs/50448502035) failed when the test factory accessed disposed services during invalid API startup. The tests now own the in-memory host through the validation and redaction assertions. A separate test starts the real API entry point and verifies that it loads the required options before the first request. Production startup, authorization and CI settings are unchanged.

The first pull request covered I+01–I+04.
