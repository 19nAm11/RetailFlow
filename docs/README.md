# RetailFlow documentation

See [project status](PROJECT_STATUS.md) for the current checkpoint, publication record and verification results.

| Area | Documents |
| --- | --- |
| Checkpoint J | [GitHub publication](checkpoint-j-github-publication-report.md), [acceptance report](checkpoint-j-acceptance-report.md), [test evidence](final-test-evidence.md), [quality gates](quality-gates.md), [load profiles](k6-baseline.md) |
| Checkpoint I+ | [GitHub publication report](checkpoint-i-plus/github-publication-report.md), [Final acceptance matrix](checkpoint-i-plus/final-acceptance.md), [security audit](checkpoint-i-plus/security-audit.md), [backend regression evidence](checkpoint-i-plus/backend-regression.md) |
| Product | [Requirements](requirements.md), [user stories](user-stories.md), [business rules](business-rules.md) |
| Registration | [Invitation design, approval and security](checkpoint-i-plus/registration-design.md), [local walkthrough](local-sign-in.md#invite-a-development-user) |
| Anonymous demo | [Architecture and fixtures](checkpoint-i-plus/demo-architecture.md), [acceptance evidence](checkpoint-i-plus/demo-acceptance.md) |
| Reliability and security | [Infrastructure access and least privilege](infrastructure-access.md), [Dependency audit and patching](dependency-security.md), [Operational logging and audit privacy](operational-logging.md), [API request limits](api-request-limits.md), [Secret management and incident response](secret-management.md), [HTTP security and deployment](http-security.md), [Security review and remediation tasks](security-review.md), [non-functional requirements](non-functional-requirements.md), [threat model](threat-model.md), [OIDC authentication](oidc-authentication.md), [authorization matrix](authorization.md) |
| System design | [Architecture](architecture.md), [database schema](database.md), [sales analytics data model](sales-analytics.md), [catalog cache evaluation](catalog-cache-evaluation.md), [EF Core persistence](ef-core.md), [REST API contract](api-contract.md), [integration events](events.md) |
| Engineering reviews | [Inventory module completion review](inventory-module-completion.md), [inventory query review](inventory-query-review.md), [Order and Inventory reliability review](order-reliability-review.md) |
| Staff UI | [Public routing and authentication audit](checkpoint-i-plus/frontend-auth-audit.md), [Local sign-in](local-sign-in.md), [frontend guide](../frontend/README.md), [integration review](frontend-integration-review.md), [accessibility](../frontend/ACCESSIBILITY.md) |
| Verification | [Final test evidence](final-test-evidence.md), [PR quality gates](quality-gates.md), [Testing strategy](testing-strategy.md), [k6 profiles and results](k6-baseline.md), [PostgreSQL load analysis](postgresql-load-analysis.md), [.NET coverage](dotnet-coverage.md), [API integration matrix](api-integration-matrix.md), [Checkpoint F acceptance](checkpoint-f-acceptance-report.md), [catalog cache benchmark](catalog-cache-benchmark.md) |
| Messaging operations | [Reliability review and failure matrix](messaging-reliability.md), [observability and demo thresholds](messaging-observability.md), [administrative event recovery](event-recovery.md), [analytics rebuild](analytics-rebuild.md) |
| Delivery | [Implementation backlog](implementation-backlog.md), [local configuration](local-configuration.md), [local PostgreSQL](local-postgresql.md), [local RabbitMQ](local-rabbitmq.md), [optional local Redis](local-redis.md), [health probes and OpenAPI](local-health.md), [contribution workflow](../CONTRIBUTING.md) |

## Architecture decisions

1. [Modular monolith with a separate Worker](adr/0001-modular-monolith.md)
2. [PostgreSQL as the inventory source of truth](adr/0002-postgresql-inventory-source-of-truth.md)
3. [Database-level concurrency control](adr/0003-database-level-concurrency-control.md)
4. [Transactional outbox](adr/0004-transactional-outbox.md)
5. [RabbitMQ for asynchronous event delivery](adr/0005-rabbitmq-event-delivery.md)
6. [React, TypeScript, and Vite for the staff UI](adr/0006-react-frontend.md)
