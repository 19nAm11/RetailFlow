# RetailFlow

RetailFlow is an inventory and order management platform for a fictional retail chain. Staff can check stock across authorized stores, reserve a cart, confirm or cancel an order, and reconcile sales against the original prices. This portfolio project runs locally with a React dashboard, an ASP.NET Core API and a background Worker.

[Run locally](#run-locally) · [API contract](docs/api-contract.md) · [Database](docs/database.md) · [Reliability matrix](docs/messaging-reliability.md) · [Documentation index](docs/README.md)

## Explore RetailFlow

With the local HTTPS server running, visit [Home](https://localhost:5173/), [Features](https://localhost:5173/features), [Architecture](https://localhost:5173/architecture) or the [interactive demo](https://localhost:5173/demo). The public demo uses fictional stores, products, stock, orders and sales. It works without an identity provider or API.

[Get Started](https://localhost:5173/register) explains invitation-only enrollment. Keycloak handles email verification, profile completion and password recovery. An invited user waits for an MFA-authorized administrator to grant store access. Follow the [local invitation walkthrough](docs/local-sign-in.md#invite-a-development-user) for development accounts and the private Mailpit inbox.

See the [Checkpoint I+ requirements and results](docs/checkpoint-i-plus/final-acceptance.md), [security audit](docs/checkpoint-i-plus/security-audit.md) and [PostgreSQL concurrency evidence](docs/checkpoint-i-plus/backend-regression.md).

## What you can do

| Area | Implemented workflow |
| --- | --- |
| Overview | Choose a store and review confirmed sales, order counts, outstanding reservations, low stock and recent orders. |
| Stores and products | Search and page through authorized records. MFA-verified administrators can create, edit and deactivate stores and catalog products. |
| Inventory | Compare physical, reserved and available units. Managers can receive stock, record corrections with reasons and review movement history. |
| Orders | Build a multi-item cart, reserve stock, inspect price snapshots and event history, and confirm or cancel an eligible reservation. The Worker expires overdue reservations. |
| Analytics | Filter confirmed sales, daily orders and top products by store and UTC date. Review current low stock independently of the sales window. |
| Access | Map OIDC identities to enabled accounts and store memberships. The API supports account provisioning and membership management. |

## Architecture

RetailFlow keeps business rules in one modular application with two independently runnable hosts. The API handles interactive requests. The Worker handles expiry, delivery, consumers and maintenance commands. PostgreSQL owns the state that decides whether an order can be accepted.

```mermaid
flowchart LR
    Visitor[Public website] --> Demo[Read-only demo]
    Demo --> Fixtures[Fictional data in the browser]
    Visitor -->|Sign in| UI[React staff dashboard]
    UI -->|Authorization code + PKCE| IDP[OIDC provider]
    UI -->|Authenticated HTTP| API[ASP.NET Core API]
    API -->|Discovery and signing keys| IDP
    API -->|Transactions and reports| DB[(PostgreSQL)]
    API -.->|Optional product summaries| Cache[(Redis)]
    Worker[.NET Worker] -->|Expire holds and claim outbox rows| DB
    Worker -->|Publish with confirms| Broker[RabbitMQ]
    Broker -->|Audit and analytics deliveries| Worker
    Worker -->|Receipts and projection updates| DB
```

| Layer | Technology and location |
| --- | --- |
| Staff application | [React 19, TypeScript, Vite, React Router, TanStack Query and Radix UI](frontend/README.md) |
| HTTP and identity | [ASP.NET Core on .NET 10](src/RetailFlow.Api), JWT bearer validation, OpenAPI in Development, Keycloak locally |
| Business rules | [Domain entities](src/RetailFlow.Domain) and [application operations](src/RetailFlow.Application) |
| Persistence and integration | [Infrastructure](src/RetailFlow.Infrastructure), EF Core migrations, Npgsql, PostgreSQL 19, RabbitMQ 4.4 and optional Redis 8 |
| Background processing | [Worker](src/RetailFlow.Worker), outbox dispatch, consumers, expiration and recovery commands |

The API validates the token and resolves the issuer and subject against PostgreSQL. Store permissions come from current memberships. A global Admin grant requires verified MFA, and an Admin still needs a suitable store assignment to adjust stock or place orders. See the [permission matrix](docs/authorization.md).

### Prevent overselling and duplicate orders

An inventory balance belongs to one store and product. Available units equal on-hand units minus reserved units. For example, reserving two of five units leaves five on hand and three available. Confirmation reduces physical stock to three. Cancellation or expiry restores availability to five.

```mermaid
stateDiagram-v2
    [*] --> RESERVED : Reserve all lines atomically
    RESERVED --> CONFIRMED : Consume held units before deadline
    RESERVED --> CANCELLED : Release holds before deadline
    RESERVED --> EXPIRED : Worker releases overdue holds
```

1. The API scopes the creation key to the caller, store and operation. A retry of the same intent resolves to the original order. Reusing the key with a different payload conflicts.
2. PostgreSQL conditionally reserves each line in product ID order. Insufficient stock on any line rolls back the transaction. The order, line prices, holds, movements, history and outbox records commit together.
3. Confirmation, cancellation and expiration serialize on the order and inventory rows. The database clock determines eligibility after lock acquisition. A competing writer cannot consume the same hold again.

See the [schema and constraints](docs/database.md), [reservation contention tests](docs/order-reservation-contention.md) and [closure races](docs/order-closure-concurrency.md).

### Recover from interrupted delivery

The Worker leases outbox rows and publishes the original event IDs with RabbitMQ publisher confirms. A crash after broker acceptance can cause redelivery. Each logical consumer commits its receipt and database effects together before acknowledging. Retry budgets, quarantine and dead-letter handling bound automatic recovery. Operators can inspect and recover retained failures using the [recovery runbook](docs/event-recovery.md). Delivery is at least once under the [documented operating assumptions](docs/messaging-reliability.md). Lost bindings and exhausted retries may require intervention.

### Keep reports traceable

- **Committed reads.** Dashboard sales and operations queries use committed PostgreSQL data. Only confirmed orders contribute revenue. Historical decimal USD line prices survive later catalog edits. Sales use confirmation time and half-open UTC windows. Daily order trends group by creation date and current status. Each panel has its own read time. [Calculation rules](docs/sales-analytics.md)
- **Eventual consistency.** The separate order analytics projection can lag. Its [audited rebuild](docs/analytics-rebuild.md) reconstructs from authoritative records and checks prices and stock effects. Historical events alone lack required price data.
- **Optional caching.** Redis caches an authorized product summary containing ID, SKU and name for up to 60 seconds. Failed invalidation can leave stale labels. PostgreSQL remains the fallback and decides stock availability on every reservation. [Cache evaluation](docs/catalog-cache-evaluation.md)

## Run locally

Use Windows with PowerShell 7.3+, Docker Desktop running Linux containers, Node.js 24 and a .NET 10 SDK compatible with [global.json](global.json). Use a patched .NET 10 runtime, at least 10.0.16 for [CVE-2026-128145](https://github.com/advisories/GHSA-jhxf-6qff-p2jg). Keep this development stack on loopback.

From the repository root, install dependencies and initialize the local services. Setup generates local credentials, configures local Keycloak and Mailpit, uses a trusted localhost development certificate, applies migrations and seeds fictional access records. Windows may prompt for certificate trust.

```powershell
dotnet restore RetailFlow.slnx --locked-mode
npm.cmd --prefix frontend ci
pwsh -NoProfile -File scripts/local-auth.ps1 Setup
```

Run each host in a separate terminal from the repository root.

```powershell
pwsh -NoProfile -File scripts/local-auth.ps1 Api
pwsh -NoProfile -File scripts/local-auth.ps1 Worker
pwsh -NoProfile -File scripts/local-auth.ps1 Web
```

Browse the [public site](https://localhost:5173) and [read-only retail demo](https://localhost:5173/demo) without signing in. For the [protected workspace](https://localhost:5173/app), sign in as `demo-manager` with the generated password on line two of the private `%LOCALAPPDATA%/RetailFlow/local-auth/manager-login.txt`, and select **Demo North**. Products, inventory and sales start empty. Follow the [sign-in guide](docs/local-sign-in.md) for Admin MFA enrollment, troubleshooting and shutdown.

Vite proxies `/api/v1` to the [loopback API](http://127.0.0.1:5080/health/ready). [Keycloak discovery](https://localhost:8443/realms/retailflow-dev/.well-known/openid-configuration) uses HTTPS. PostgreSQL listens locally on port 15432 and RabbitMQ on 5672. Redis is optional. Never put credentials in Vite variables or commit generated settings. See [configuration](docs/local-configuration.md).

### Try the invitation workflow

Use a fresh fictional username each time. From the repository root, run the invitation helper after Setup.

```powershell
pwsh -NoProfile -File scripts/local-auth.ps1 Invite -Username invite-visitor
```

Open [Mailpit](http://127.0.0.1:8025/) using the private `%LOCALAPPDATA%/RetailFlow/local-auth/mailpit-auth` file. Complete the emailed actions at Keycloak and return to [registration](https://localhost:5173/register) to sign in. The account remains pending until an MFA-authorized administrator [assigns a store role](docs/checkpoint-i-plus/registration-design.md#enrollment-lifecycle). Use **Check access** after approval. Settings shows current roles and links to the provider for profile and password changes. Keep the development inbox private.

### Optional observability

Run `pwsh -NoProfile -File scripts/local-observability.ps1 Start` and use the `Login` action privately. Append `-Observability` to the API and Worker commands above. The [local dashboard walkthrough](docs/local-observability.md) shows how to inspect an HTTP request, follow one order into both consumers, diagnose Worker failures, view metrics and stop the separate Compose project. The standard startup commands leave this profile disabled.

For engineer handoff and incident response, see the [operations runbook](docs/runbook.md) and [operational readiness report](docs/operational-readiness.md).

For production image builds and container operations, see the [API container guide](docs/api-container.md) and [Worker container guide](docs/worker-container.md).

To run the complete backend in Docker with optional fictional data, see the [local backend Compose guide](docs/local-backend-compose.md).

For the hosted demo design, cost assumptions, and deployment gates, see the [Azure deployment plan](docs/azure-deployment-plan.md).
For the private staging setup, migration and readiness gates, and order-processing smoke test, see the [staging deployment runbook](docs/staging-deployment.md).
For CI-gated releases to the private staging environment, see the [GitHub Actions deployment pipeline](docs/staging-deployment-pipeline.md).
For the Azure Static Web Apps build, Auth0 settings, and hosted checks, see the [frontend deployment runbook](docs/frontend-deployment.md).
For configuration and startup validation across local, test, staging and demo, see the [environment matrix](docs/environments.md).
For release smoke scenarios and fixture recovery, see the [post-deployment smoke runbook](docs/post-deployment-smoke.md).
For staging image rollback and schema compatibility checks, see the [application rollback runbook](docs/application-rollback.md).
For Azure PostgreSQL backup retention, cost and the private restore drill, see the [Azure recovery runbook](docs/azure-postgresql-recovery.md).
For deployment security findings, release blockers and hosted verification, see the [Azure deployment security review](docs/deployment-security-review.md).
For Azure estimates, usage evidence, budget alerts and decommissioning, see the [resource usage and cost review](docs/azure-cost-review.md).
For candidate verification and hosted release gates, see the [final deployment audit](docs/final-deployment-audit.md).

## Verify a checkout

See the [Checkpoint K security review](docs/security-review.md) for the hardening evidence and production release gaps. If you have an existing PostgreSQL Bookworm development volume, follow the [logical migration procedure](docs/local-postgresql.md#migrate-an-existing-bookworm-volume) before starting the updated stack. The [Checkpoint J acceptance report](docs/checkpoint-j-acceptance-report.md), [testing strategy](docs/testing-strategy.md) and [fault matrix](docs/fault-injection.md) document the earlier QA results and operator drills.

The .NET integration suite uses Docker for disposable infrastructure, including PostgreSQL. Run the following commands from the root after installing dependencies.

```powershell
dotnet format whitespace RetailFlow.slnx --no-restore --verify-no-changes
dotnet build RetailFlow.slnx -c Release --no-restore
pwsh -NoProfile -File scripts/test.ps1
```

The script requires passing unit and integration results. Use `pwsh -NoProfile -File scripts/test.ps1 -Coverage` for [line and branch reports](docs/dotnet-coverage.md) and coverage enforcement. The [PR quality gates](docs/quality-gates.md) list the required checks and separate performance schedule. See the [final test evidence](docs/final-test-evidence.md) for actual runs, remaining gaps and release limitations.

```powershell
Set-Location frontend
npm.cmd ci
npm.cmd run check
npm.cmd run build
npm.cmd run test:preview
npx.cmd playwright install chromium
npm.cmd run test:e2e
npm.cmd run test:e2e:stack
# With the local sign-in stack running
node --use-system-ca scripts/smoke-local-auth.cjs
```

The frontend CI job runs ESLint, Prettier, TypeScript, Vitest, the production build and both [Playwright suites](frontend/README.md#isolated-playwright-tests). The fast suite covers responsive navigation, accessibility and simulated failures. The stack suite exercises MFA sign-in, product creation, receiving, order confirmation and cancellation, sales analytics, stock conflicts and denied viewer writes against disposable Keycloak and PostgreSQL on local Docker. Only the separate manager and [invitation smoke tests](docs/local-sign-in.md#invite-a-development-user) need the development environment. See the [integration review](docs/frontend-integration-review.md) and [accessibility review](frontend/ACCESSIBILITY.md).

### API load testing

With PowerShell 7, local Docker and k6 v1.6.1 on PATH, start with `pwsh -NoProfile -File scripts/k6.ps1 -Profile smoke` from the repository root. Use `load`, `stress` or `soak` for paced concurrent users and `mixed` or `perf01` for fixed arrival rates. The runner creates disposable PostgreSQL and Keycloak instances, counts expected shortages separately and checks committed stock and orders. See [k6 profiles, environment and measured results](docs/k6-baseline.md).

## Limitations and next steps

- Account and membership administration and reorder-threshold editing are API-only. The live orders page lacks CSV export.
- Combined analytics accepts up to 100 stores. Changes from other sessions appear on subsequent reads or refresh. The UI has no push updates.
- Local tests do not establish production availability, multi-node broker recovery or complete assistive-technology coverage. Future work includes deployment hardening, operational recovery drills and broader browser testing.
- The [backlog](docs/implementation-backlog.md) describes intended scope. [Project status](docs/PROJECT_STATUS.md) distinguishes local verification from published work. The project has no production release.

## Contributing and license

See [CONTRIBUTING.md](CONTRIBUTING.md) for the review workflow. [LICENSE.template](LICENSE.template) is a proposed MIT template. The rights holder has not adopted a project license in this repository.
