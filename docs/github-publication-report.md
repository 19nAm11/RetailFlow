# RetailFlow GitHub publication report

**18 December 2026 · [19nAm11/RetailFlow](https://github.com/19nAm11/RetailFlow) · `main`**

The existing public repository received the implementation through P129 by a normal fast-forward push. The original README commit remains an ancestor. No branch history, Git identity or repository visibility settings were changed. This review covers the published snapshot and does not certify every backlog requirement or a production deployment.

## Published source

| Commit | Contents |
| --- | --- |
| [8653a8c](https://github.com/19nAm11/RetailFlow/commit/8653a8cb14f987fb399df14ea24ebebc891f7a55) | Original repository baseline |
| [c457ee3](https://github.com/19nAm11/RetailFlow/commit/c457ee379769569971519d2acb3bcd80721bae2a) | API, Application, Domain, Infrastructure, Worker, PostgreSQL migrations, backend tests, Compose and pull request checks |
| [ac58499](https://github.com/19nAm11/RetailFlow/commit/ac58499dade0e7b6d4b752cd289f256e12f91134) | React dashboard, local Keycloak configuration, authentication helper, browser and component tests |
| [1ff98a2](https://github.com/19nAm11/RetailFlow/commit/1ff98a282b41f5ade3fa6cc48ed4cd804a6e0356) | README, engineering documentation, contribution guidance and reproducible HTTP benchmark harness |

After the source push, local `main`, fetched `origin/main` and GitHub's advertised branch tip all resolved to **`1ff98a282b41f5ade3fa6cc48ed4cd804a6e0356`**. The GitHub recursive tree matched all 471 local file paths, including 186 under `src/`, 97 under `tests/`, 121 under `frontend/`, 43 under `docs/` and four benchmark files. This report is a subsequent documentation-only commit. Its [file history](https://github.com/19nAm11/RetailFlow/commits/main/docs/github-publication-report.md) identifies the publication record separately from the tested source.

## Local verification

Checks ran on Windows with .NET SDK 10.0.404, Node.js 24.20.0 and Docker Desktop running Linux containers. The [README](../README.md#verify-a-checkout) lists the reproduction commands.

| Check | Observed result |
| --- | --- |
| Locked solution restore and Release build | Passed for all seven solution projects. Build reported zero warnings and zero errors. |
| Backend tests via `scripts/test.ps1` | 476 integration and 96 unit tests passed, zero failed or skipped. Includes PostgreSQL and messaging fault tests. |
| Backend formatting | Corrected whitespace and UTF-8 encoding reported by the CI command. Verification passed. The rebuilt solution passed all 96 unit tests and 41 focused integration tests after formatting. These reruns overlap the full suite. |
| Frontend clean install and build | Restarted the local Vite server to release a Windows file lock. `npm.cmd ci` and the Vite production build passed. |
| `npm.cmd run check` | ESLint, Prettier, TypeScript and all 113 Vitest tests passed. The retry test now awaits the state update inside React's `act`. |
| `npm.cmd run test:e2e` | 57 Chromium tests passed, including desktop and mobile accessibility scenarios. Browser fixtures simulate identity and server responses. |
| Live local smoke check | Keycloak discovery, PKCE sign-in, account verification, dashboard data, six primary screens, supporting read routes and provider logout passed. The API returned 401 for anonymous access, 403 for unauthorized store and Admin requests, and 404 for an unknown order. An unregistered callback was rejected. |
| Catalog benchmark | The standalone Release build and runner syntax checks passed. Historical measurements were not rerun. Raw benchmark logs and local archives remain excluded. |
| GitHub Actions | GitHub returned zero runs for the verified source SHA. The [workflow](../.github/workflows/ci.yml) runs on pull requests only and covers backend checks. No hosted CI pass is claimed. |

## Publication safeguards

- Reviewed the initial local and fetched history, candidate files, ignored locations and staged groups. A checksum-verified Gitleaks 8.30.1 scan found no leaks in the original history, staged source groups or four-commit source history. Supplemental pattern and local credential comparisons found no confirmed credentials in the published files. Scanning cannot guarantee detection of every secret.
- Reviewed example settings, fictional identity fixtures, placeholder connection strings and synthetic test tokens. Removed workstation-specific paths from documentation. Verified that generated credentials, the private development environment, TLS material, caches, database backups, build outputs, dependencies, browser traces and local test results remained excluded.
- Locked restore and the transitive NuGet package check reported no vulnerable packages. The npm install audit reported zero vulnerabilities. Dependency checks do not cover the host runtime or every container image.
- **Runtime action before deployment.** Local verification used .NET runtime 10.0.15. Update the host to a patched runtime before exposing services to untrusted traffic. The API already pins `Microsoft.Bcl.Cryptography` 10.0.16. The separate runtime advisory lists .NET 10.0.16 as the fixed version. [Microsoft advisory](https://github.com/advisories/GHSA-jhxf-6qff-p2jg)

## Remaining boundaries

The live check used a fictional store manager. Admin MFA enrollment and a complete live mutation walkthrough were outside that smoke check. The [frontend review](frontend-integration-review.md) covers API-only actions and refresh behavior. The [messaging matrix](messaging-reliability.md) records recovery assumptions and unverified production failure modes. The [license template](../LICENSE.template) remains unadopted. No Checkpoint I+ work or deployment was performed.
