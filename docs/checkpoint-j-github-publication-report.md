# Checkpoint J GitHub publication report

**Published and verified** on 23 December 2026 at 00:28 UTC (22 December on the test workstation). [RetailFlow](https://github.com/19nAm11/RetailFlow) accepted [PR #4](https://github.com/19nAm11/RetailFlow/pull/4) from `codex/checkpoint-j-qa` into `main` after all three checks passed.

## Source revision

| Reference | SHA |
| --- | --- |
| Previous main | [`cb43ac8791f768547d7b2a93b9eca2c00e1891d8`](https://github.com/19nAm11/RetailFlow/commit/cb43ac8791f768547d7b2a93b9eca2c00e1891d8) |
| Tested feature head | [`8b27a4848e9ad502461c725db22945ee7797356c`](https://github.com/19nAm11/RetailFlow/commit/8b27a4848e9ad502461c725db22945ee7797356c) |
| Verified remote main after the source merge | [`6498e843c732ca3328afb09370739ecd3ada46ae`](https://github.com/19nAm11/RetailFlow/commit/6498e843c732ca3328afb09370739ecd3ada46ae) |
| Source tree | `7c873ec440972c274cdb56e314469eaf03d27d1f` |

After the merge, `git fetch origin`, `git ls-remote` and GitHub's commits API agreed on the source revision. Both parents are ancestors of that revision. Comparing the candidate to the fetched merge produced an empty diff. All 593 file paths, modes and blob IDs matched the complete GitHub tree.

This report records the source merge. It follows in a documentation PR from `codex/checkpoint-j-publication-report` so that the actual merge SHA and hosted results can be recorded. See the [report history](https://github.com/19nAm11/RetailFlow/commits/main/docs/checkpoint-j-github-publication-report.md) and [publication PR](https://github.com/19nAm11/RetailFlow/pulls?q=is%3Apr+head%3Acodex%2Fcheckpoint-j-publication-report) for the subsequent documentation commit and merge.

## Commits and files

| Commit | Message |
| --- | --- |
| [`5d20835bc129cdab25ca397e757f0b2553fce82d`](https://github.com/19nAm11/RetailFlow/commit/5d20835bc129cdab25ca397e757f0b2553fce82d) | test: verify order and inventory invariants, access policies and process recovery |
| [`bf834f3b362c3e30c579c23c69bcb630674a33b9`](https://github.com/19nAm11/RetailFlow/commit/bf834f3b362c3e30c579c23c69bcb630674a33b9) | test(e2e): exercise checkout, access denial and sales with isolated Keycloak and PostgreSQL |
| [`c5dae9ccb672e0ed64e1044017f8b3cb2bf0f6db`](https://github.com/19nAm11/RetailFlow/commit/c5dae9ccb672e0ed64e1044017f8b3cb2bf0f6db) | perf: add isolated k6 profiles and simplify account-only authorization queries |
| [`2ee93c8a2b82455167485417cd1078c1e2f44b15`](https://github.com/19nAm11/RetailFlow/commit/2ee93c8a2b82455167485417cd1078c1e2f44b15) | ci: enforce coverage, dependency and browser checks and schedule isolated benchmarks |
| [`8b27a4848e9ad502461c725db22945ee7797356c`](https://github.com/19nAm11/RetailFlow/commit/8b27a4848e9ad502461c725db22945ee7797356c) | docs: trace Checkpoint J requirements to verification results and release gaps |

The [complete file list](https://github.com/19nAm11/RetailFlow/pull/4/files) includes 138 changes, 15,455 insertions and 630 deletions.

| Area | Files | Contents |
| --- | ---: | --- |
| Tests | 78 | Shared fixtures, xUnit, database and HTTP contracts, access matrix, stock and order contention, RabbitMQ recovery, process faults, k6 and gate tests |
| Frontend | 13 | Playwright projects, test hosts, reusable selectors, workflows, configuration and documentation |
| Scripts | 5 | Test orchestration, dependency and coverage checks, browser result validation and k6 |
| Application | 1 | [Account-only query](../src/RetailFlow.Infrastructure/Persistence/ApplicationAccessResolver.cs) with a regression test for permissions, MFA and account status |
| Repository controls | 3 | Two [workflows](../.github/workflows) and the Gitleaks configuration |
| Documentation | 38 | README, contribution guide, 36 files under docs including traceability, reports and sanitized measurements |

## Verification

[CI run 51206606884](https://github.com/19nAm11/RetailFlow/actions/runs/51206606884) succeeded on the reviewed head. [Build and test](https://github.com/19nAm11/RetailFlow/actions/runs/51206606884/job/158162550336), [Frontend and isolated browser tests](https://github.com/19nAm11/RetailFlow/actions/runs/51206606884/job/158162550937) and [PR quality gate](https://github.com/19nAm11/RetailFlow/actions/runs/51206606884/job/158168448538) all completed successfully. The workflow runs on PRs, merge groups and manual dispatch. Post-merge verification compared Git objects.

Local Windows and hosted Ubuntu results agreed. Each run passed 142 unit, 549 integration, 143 Vitest, 10 Node, 86 Chromium browser and six isolated full-stack tests. **936 passed per run, zero failed or skipped.** Restore, security checks, compilation, formatting, lint, type checks, preview and coverage gates passed. See the [acceptance report](checkpoint-j-acceptance-report.md) for commands, coverage and environment.

Each of three local 500-request trials produced exactly 100 successful reservations and 400 expected shortages. PostgreSQL recorded 100 on hand, 100 reserved and zero available. No overselling, duplicate keys or unexpected results occurred.

| Local k6 run | Requests | Req/s | p50 / p95 / p99 ms | Expected conflicts | Unexpected errors |
| --- | ---: | ---: | ---: | ---: | ---: |
| Smoke | 62 | 4.03 | 6.50 / 61.40 / 341.30 | 2 | 0 (0%) |
| Mixed | 1,200 | 20.00 | 5.00 / 21.00 / 25.01 | 0 | 0 (0%) |

[Database reconciliation](test-evidence/final/publication.json) passed for both runs. The local Kestrel replica shared the host with k6 and used disposable PostgreSQL and Keycloak. No Worker or external ingress participated. The [earlier load, stress and abbreviated soak](k6-baseline.md) were separate runs.

## Security and release limits

- Gitleaks found no exposed secrets across all 18 inherited commits, the candidate files, staged groups and 23 pre-merge commits including merge diffs. The compressed benchmark streams were also checked after decompression. The narrow exception covers three recorded source hashes in specified report fields.
- Local secrets, environment overrides, generated dependencies, builds, diagnostics and raw browser results stayed outside Git. The tests use synthetic records and disposable identities. No credentials were published in the reports.
- GitHub reported no branch protection on main at review time. The merge required all three passing checks and an unchanged head and base. Maintainers should require **PR quality gate** in repository settings. No settings were changed.
- **Recommended next milestone** — deployment and operational verification. First verify credential revocation, the timed 100-event broker recovery drill, restore procedures and deployed HTTPS performance with the Worker active. Production readiness remains unverified. No Checkpoint K work was started.
