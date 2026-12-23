# .NET test coverage

## Reproduce locally

Run in PowerShell 7 from the repository root with the SDK from [global.json](../global.json) and local Docker. Leave both service overrides unset. The [fault tests](fault-injection.md) stop disposable services and test-owned child processes. Never supply shared or production connections.

```powershell
if ($env:RETAILFLOW_TEST_POSTGRES -or $env:RETAILFLOW_TEST_RABBITMQ) { throw 'Use disposable Testcontainers' }
dotnet restore RetailFlow.slnx --locked-mode
if ($LASTEXITCODE) { exit $LASTEXITCODE }
dotnet build RetailFlow.slnx -c Release --no-restore
if ($LASTEXITCODE) { exit $LASTEXITCODE }
./scripts/test.ps1 -Coverage
```

Omit `-Coverage` for the ordinary test gate. To iterate on business logic after the build, run `dotnet test tests/RetailFlow.UnitTests -c Release --no-build -p:CollectCoverage=true`. Standalone reports go to the test project by default. Avoid concurrent builds or coverage runs against the same binaries. If collection is interrupted, rebuild with `dotnet build RetailFlow.slnx -c Release --no-restore --no-incremental` before repeating.

## Reading the results

[The runner](../scripts/test.ps1) prints a fresh `TestResults/ci/<run-id>` path. The [pull request workflow](../.github/workflows/ci.yml) writes a table to the job summary and uploads reports in `retailflow-test-results`. Inspect one run at a time.

| File | Use |
| --- | --- |
| `RetailFlow.UnitTests.trx`, `RetailFlow.IntegrationTests.trx` | Test identities, outcomes, durations and diagnostics. Both suites must run and every discovered case must pass. |
| `unit/coverage.cobertura.xml` | Domain and Application exercised by unit tests alone. |
| `combined/coverage.cobertura.xml` | All five production assemblies after merging the unit and integration hits. Use this report alone for downstream import. |
| `summary.md`, `summary.json` | Report by scope, area and assembly. JSON contains the integer numerators and denominators. |
| `business-gaps.json` | Domain and Application source locations with missed lines or branches. A hit line can still have untaken branches. A null `LineHit` indicates a branch with no matching line counter in its method. Filter by `Scope` before counting. |
| `unit/coverage.json`, `combined/coverage.json` | Local Coverlet data. The first is the merge input. These files can include absolute paths and are omitted from CI uploads. |

Inspect remaining business decisions for a particular run with the following command, replacing the path with the one printed by the runner.

```powershell
Get-Content 'TestResults/ci/<run-id>/business-gaps.json' -Raw | ConvertFrom-Json |
    Where-Object Scope -eq combined |
    Sort-Object File, Line | Format-Table File, Line, LineHit, MissingBranches
```

## Measurement rules

- Both xUnit projects pin Coverlet MSBuild 6.0.4 as a private dependency and use the same [instrumentation settings](../tests/Directory.Build.targets). Release builds use the same PDBs for both suites. Coverlet merges hits by code location. Adding the two reports' counters or averaging their percentages would double count shared code.
- Domain contains business invariants. Application contains use cases, access rules and business contracts. Infrastructure, API and Worker are reported individually as adapters. The main report excludes test assemblies, automatic property accessors, generated source paths, designer files and EF migrations. The migration directory also contains handwritten SQL. Verify that through [database migration tests](ef-core.md#postgresql-tests). Avoid excluding compiler-generated async state machines wholesale.
- [The summary script](../scripts/coverage-summary.ps1) counts Coverlet JSON line and branch hits independently and reconciles all four counts with the Cobertura root. Some compiler branches lack a matching source line in their method. Adding up the XML line annotations alone missed 210 adapter branches in the first full run. It checks expected assemblies, nonempty coverage, root totals and stable business denominators across the merge. Missing reports or inconsistent hits fail the run. Percentages truncate to two decimal places. The [PR quality gate](quality-gates.md#coverage-policy) enforces per-assembly line and branch floors using the unrounded counts.
- Line and branch coverage measure execution. They cannot establish correct data, isolation or recovery. Check the assertions, PostgreSQL evidence and fault outcomes separately. Forced child exits may end before counters flush. SQL, generated migrations, remote services and the frontend have separate verification.

## Unit baseline and added checks

Both local Release runs used the same filters and production sources. The baseline passed 119 cases. The revised suite passed 142.

| Business assembly | Lines before | Lines after | Branches before | Branches after |
| --- | ---: | ---: | ---: | ---: |
| Domain | 287/320 (89.68%) | 303/320 (94.68%) | 167/201 (83.08%) | 190/201 (94.52%) |
| Application | 67/168 (39.88%) | 96/168 (57.14%) | 56/134 (41.79%) | 88/134 (65.67%) |

| Risk revealed by the unit baseline | New regression evidence |
| --- | --- |
| A malformed role or an admin label might grant store privileges. | [Store permissions](../tests/RetailFlow.UnitTests/StoreAccessTests.cs) require exact permissions for each membership role and no permissions for unrecognized labels. The [API matrix](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.PermissionMatrix.cs) checks actual authorization. |
| An unauditable adjustment or invalid order movement might change physical or held units. | [Inventory service](../tests/RetailFlow.UnitTests/InventoryServiceTests.cs) checks identifiers and distinct receipt and correction reasons before persistence. [Balance tests](../tests/RetailFlow.UnitTests/InventoryBalanceTests.cs) check actor attribution, event linkage, worker release deltas and stale updates after a threshold edit. |
| A rejected multi-field edit could partly apply, erase a description or change the product's availability. | [Product updates](../tests/RetailFlow.UnitTests/ProductTests.cs) reject fractional cents atomically, test explicit clearing versus omission and preserve the audit time on a no-op. |
| Disabling a store could succeed after invalid edits or a conflicting save. | [Store updates](../tests/RetailFlow.UnitTests/UpdateStoreTests.cs) check the real use case and entity. Only the writer boundary is substituted to observe save attempts and report a conflict. |

The first combined report exposed an additional gap. An already inactive store fails authorization before the order transaction starts. The [store deactivation race](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.OrderCreation.cs) holds an uncommitted deactivation until PostgreSQL shows the order waiting for the store lock. It verifies 403 after the deactivation commits, no business writes or abandoned idempotency claim, and successful reuse of the original key after reactivation.

## Verified combined results

The local Release run on December 22, 2026 passed 142 unit and 542 integration cases with no failures or skips. The merged report measured 4,582 of 4,843 lines (94.61%) and 2,162 of 2,562 branches (84.38%). The totals use the summed hit and opportunity counts across the five assemblies. The local run ID was `9db04cf186b24de487064815cf535e14`. Report artifacts are ignored by Git.

| Area | Assembly | Lines | Branches |
| --- | --- | ---: | ---: |
| Business | RetailFlow.Domain | 309/320 (96.56%) | 191/201 (95.02%) |
| Business | RetailFlow.Application | 166/168 (98.80%) | 130/134 (97.01%) |
| Adapter | RetailFlow.Worker | 547/725 (75.44%) | 350/565 (61.94%) |
| Adapter | RetailFlow.Infrastructure | 1952/1989 (98.13%) | 568/651 (87.25%) |
| Adapter | RetailFlow.Api | 1608/1641 (97.98%) | 923/1011 (91.29%) |

## Remaining risks

1. **Worker recovery and retries.** Prioritize interrupted approved replay around the source ACK, invalid broker retry metadata, and the maintenance command entry points. The existing tests exercise many services directly. A hosted test of a service does not necessarily exercise the executable's startup or command parsing. See the [fault procedures](fault-injection.md) and [delivery matrix](messaging-reliability.md).
2. **Business invariants.** Remaining branches include stale product update times when the stored timestamp is ahead of the API clock, missing movement identity and correlation IDs, malformed movement text and invalid balance timestamps. Prefer state-based tests that prove a rejection leaves the whole operation unchanged. Constructor lines used only by EF and defensive default switch arms also appear in the report. Avoid constructing impossible states with reflection.
3. **Persistence and dependencies.** Review untested idempotency recovery branches and cache failure handling with real dependencies. Preserve concurrency and fault assertions even if another test already hits the same lines. Coverage cannot detect every ordering or establish a delivery guarantee.
