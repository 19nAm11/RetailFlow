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

The [PR quality gates](docs/quality-gates.md) describe the required checks, coverage floors, local commands and scheduled tests. [CI](.github/workflows/ci.yml) runs the full .NET suites and the frontend checks on every pull request. Use local Docker with Linux containers, PowerShell 7, Node 24 and the SDK from `global.json`. Keep external service overrides unset. Some integration tests intentionally stop disposable services and test processes.

Stop at the first failing command. Review TRX, merged coverage and concurrency evidence in the `retailflow-test-results` artifact. A missing or skipped mandatory check blocks acceptance.

When changing dependencies, run `dotnet restore RetailFlow.slnx --use-lock-file --force-evaluate`, review the resulting `packages.lock.json` changes, and include them with the project changes. Locked restore rejects dependency graphs that differ from the lock files.

For frontend changes, run the [frontend and browser checks](README.md#verify-a-checkout) locally. Report the commands and actual results. For a documentation change, check links and `git diff --check`. For implementation changes, follow the [release criteria](docs/non-functional-requirements.md) and use the appropriate unit, PostgreSQL integration, messaging, or browser tests.
