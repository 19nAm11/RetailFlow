# Contributing to RetailFlow

## Branch and commit workflow

- Use `main` as the default branch and release baseline. Create a short-lived branch from current `main` for one backlog task or tightly scoped change. Use names such as `feat/fnd-01-solution`, `fix/order-expiry`, or `docs/repository-setup`.
- Use concise, imperative commit subjects. Conventional prefixes such as `feat:`, `fix:`, `docs:`, and `chore:` make the change easier to find. Link the applicable [backlog](docs/implementation-backlog.md) task in the pull request.
- Open pull requests against `main`. Review database changes, permission changes, and contract changes with their verification evidence. Squash-merge completed work and delete the feature branch after merge.
- When CI is available, require pull requests and passing checks on `main` where GitHub settings support enforcement. The project does not need a long-lived `develop` branch. Tag releases from a verified commit on `main`, starting with `v1.0.0`.

## Configuration and secrets

- Commit placeholder examples such as `.env.example`, shared VS Code configurations, dependency manifests, and lockfiles. Keep real local values in ignored `.env` files, .NET user secrets, or deployment secret stores.
- Use the checked-in `.editorconfig` for source formatting. Git normalizes text line endings. Windows batch scripts use CRLF in the working tree.
- Review staged settings and diffs before committing. Ignore rules only cover matching untracked files. If a live credential enters the repository, rotate or revoke it and handle any required history cleanup with the repository owner.

## Pull request checks

The [CI workflow](.github/workflows/ci.yml) runs on pull requests on Ubuntu 24.04. It uses the .NET 10 SDK from `global.json`, caches NuGet packages by lock-file content, and checks the Release build. Testcontainers starts disposable PostgreSQL for the database integration tests. For a local run, start Docker in Linux container mode and run the same commands from the repository root with that SDK and PowerShell 7 installed. See the [PostgreSQL test guide](docs/ef-core.md#postgresql-tests) for running the database suite on its own.

```powershell
dotnet restore RetailFlow.slnx --locked-mode
dotnet format whitespace RetailFlow.slnx --no-restore --verify-no-changes
dotnet build RetailFlow.slnx --configuration Release --no-restore
pwsh -File scripts/test.ps1
```

Stop at the first failing command. The test script runs the solution's available tests and fails on non-passing results or a missing integration suite result. Each run writes fresh TRX reports under `TestResults/ci/`, and GitHub Actions uploads them as `retailflow-test-results`.

When changing dependencies, run `dotnet restore RetailFlow.slnx --use-lock-file --force-evaluate`, review the resulting `packages.lock.json` changes, and include them with the project changes. Locked restore rejects dependency graphs that differ from the lock files.

For frontend changes, run the [frontend and browser checks](README.md#verify-a-checkout) locally. The current pull request workflow covers the backend. Report the commands and actual results. For a documentation change, check links and `git diff --check`. For implementation changes, follow the [release criteria](docs/non-functional-requirements.md) and use the appropriate unit, PostgreSQL integration, messaging, or browser tests.
