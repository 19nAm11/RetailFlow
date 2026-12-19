# RetailFlow project status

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

Phase 1 ends at I+04. I+05 is outside this publication.
