# RetailFlow v1.0 architecture

RetailFlow is a modular monolith with an ASP.NET Core API and a separately runnable .NET Worker. The two hosts share application and domain code and use one PostgreSQL database. A React staff UI calls the API. RabbitMQ delivers integration events after the business transaction commits. This document describes the v1.0 design. See the [implementation overview](../README.md) and [integration review](frontend-integration-review.md) for current coverage and limitations.

The design implements the [product requirements](requirements.md), [user stories](user-stories.md), [business rules](business-rules.md), [non-functional requirements](non-functional-requirements.md), and [threat model](threat-model.md).

## Runtime topology

```mermaid
flowchart TB
    Browser[Staff browser] -->|HTTPS| Frontend[React UI host]
    Frontend -->|Same-origin API proxy| API[ASP.NET Core API]
    API -->|Queries and transactions| DB[(PostgreSQL)]
    Worker[.NET Worker] -->|Expiry, outbox, and inbox| DB
    Worker -->|Publish events| Broker[RabbitMQ]
    Broker -->|Deliver events| Worker
```

| Component | Responsibility |
| --- | --- |
| React frontend | TypeScript and Vite build the staff UI. The browser handles navigation, input feedback, and presentation of server results. It keeps the order-create key stable across transport retries and refreshes order and inventory views after outcomes. Displayed quantities are advisory until the API commits a write. |
| API | Own the HTTP contract, OpenAPI, authentication, request validation and limits, error mapping, health endpoints, and dependency injection for the web host. Forward commands and queries to Application with an authenticated actor and cancellation context. Return success only after a required business commit succeeds. |
| Application | Organize commands and queries around use cases. Enforce role and store scope, including lookups, replays, and authorization changes. Orchestrate transactions, domain rules, idempotency, and audit/event creation. Define the persistence and integration interfaces needed by these workflows. |
| Domain | Own order states, stock quantities, allowed stock deltas, and invariants. Evaluate transitions against the decision time supplied by the application. Keep domain types independent of HTTP, identity providers, EF Core, and RabbitMQ. |
| Infrastructure | Implement EF Core 10/Npgsql persistence, migrations, PostgreSQL-specific locking and time queries, transactional audit/outbox writes, and RabbitMQ transport. Provide identity and telemetry adapters where needed. Keep transport and database details behind the relevant Application interfaces. |
| PostgreSQL | Authoritative store for access assignments, catalog and store data, inventory, orders, idempotency bindings, audit history, outbox, and consumer processing records. Enforce uniqueness, referential integrity, and row-local inventory bounds. Derive `available` from `on_hand - reserved`. |
| .NET Worker | Run bounded expiry, outbox publishing, and RabbitMQ consuming loops with separate cancellation and retry policies. Call the same Application transition rules as the API. Isolate the loops so broker failure leaves expiry able to continue. |
| RabbitMQ | Route durable integration events and redeliver when necessary. Publisher and consumer identities have scoped permissions. Broker delivery never grants authority to change inventory. |
| Optional Redis | The [optional local Compose profile](local-redis.md) supports a short-lived cache of global product summaries after store authorization. See the [benchmark](catalog-cache-benchmark.md) before enabling it. Authorization, inventory writes, availability decisions, and idempotency always use PostgreSQL. |

## Modules and dependency direction

| Module | Owns |
| --- | --- |
| Access | Identity integration, role and store assignments, access changes, and authorization decisions. Check current account permissions on each protected request. |
| Stores and Catalog | Stable store and SKU identifiers, names, and controlled provisioning. Supplies reference data for inventory and ordering. |
| Inventory | Store/SKU balances, receipts, corrections, stock deltas, and inventory history. Balance changes enter through authorized application commands. |
| Orders | Order lines and state, expiry timestamps, create idempotency, and orchestration of all-line stock movement. |

Organize these modules within the planned project layers. Orders calls Inventory's application-level stock operations in the same database transaction. Stores and Catalog supplies the referenced store and SKU data. Keep outbox delivery and consumer persistence in Infrastructure under Worker orchestration. Modules share a database and transaction boundary, with explicit ownership of writes. A single EF Core context is sufficient for v1.0.

Arrows show compile-time dependencies. Hosts reference Infrastructure to register implementations in their composition roots. Feature workflows call the Application interfaces, which Infrastructure implements.

```mermaid
flowchart TB
    API[API host] --> App[Application]
    Worker[Worker host] --> App
    API --> Infra[Infrastructure]
    Worker --> Infra
    Infra --> App
    App --> Domain[Domain]
    Infra --> Domain
```

React depends on the public HTTP contract, with no dependency on server assemblies or database access. API and Worker do not reference each other. The Worker uses Application in-process for expiry and event handling. It does not call the API to expire an order.

## Persistence and transaction boundaries

Use PostgreSQL `READ COMMITTED` transactions. Lock the existing order first for a terminal transition and acquire affected inventory rows in consistent product ID order within the store. A reservation acquires its balance row through a conditional update. Corrections lock the same balance row before applying a change. Use an atomic insert-on-conflict path when establishing the first balance for a SKU. An absent balance presents as zero available. Keep transactions short and exclude broker calls and network-dependent work. Use parameterized SQL for provider-specific locking and clock queries where EF Core's ordinary query abstractions are insufficient. [PostgreSQL row locks](https://www.postgresql.org/docs/current/explicit-locking.html#LOCKING-ROWS)

| Operation | Atomic database effects and outcome |
| --- | --- |
| Inventory lookup or order query | Scope the query to authorized stores and read committed state. A multi-value response that promises a single snapshot reads those values in one query or a consistent read transaction. |
| Stock receipt or correction | Lock the target balance, validate the signed change, and commit on-hand change, applicable audit history, and one logical outbox event together. |
| Create order | Validate the cart and authorization. Resolve the create key scoped to actor and operation under a uniqueness constraint. The winning transaction creates `Reserved`, reserves all lines, binds the key and normalized cart, and writes audit history and one logical outbox event. Equivalent duplicates return the original order ID and changed carts return `409`. If a provisional insert loses the key race, roll it back and read the committed winner in a fresh transaction. |
| Confirm, cancel, or expire | Lock the order and its inventory rows. Recheck the current state and take the database decision time after waits. Confirm/cancel require time strictly before expiry. Expiry requires time at or after the deadline. Commit terminal status, every stock delta, audit history, and one terminal outbox event together. Repeats and losing transitions add no effects. |
| Grant or revoke access | Commit assignment changes and the access audit in one transaction. The next protected request resolves current access from the database, including retries of earlier orders. |
| Consume an event | Commit the processing result and unique `(consumer, event_id)` deduplication record together. Acknowledgment occurs after that transaction ends successfully. |

Use a unique store/SKU key, a unique SKU per order, positive order quantities, foreign keys, a unique scoped create key, and balance checks for `0 <= reserved <= on_hand`. `reserved` equals the committed sum of pending order quantities by store and SKU, including orders overdue but awaiting release. That cross-row invariant is maintained by the transaction workflows and verified by reconciliation tests. Index pending orders by expiry, outbox candidates by dispatch eligibility, and store-scoped inventory and order queries by their lookup keys. Store UTC instants and use PostgreSQL `clock_timestamp()` for the transition decision so a lock wait does not preserve a transaction-start timestamp. [PostgreSQL date and time functions](https://www.postgresql.org/docs/current/functions-datetime.html#FUNCTIONS-DATETIME-CURRENT)

```mermaid
sequenceDiagram
    participant B as Browser
    participant A as API
    participant U as Application
    participant P as PostgreSQL
    B->>A: Submit cart and create key
    A->>U: Pass authenticated actor and command
    U->>P: Verify store access and resolve key
    alt Equivalent replay
        P-->>U: Original order ID
    else New valid reservation
        U->>P: Lock balances and validate all lines
        U->>P: Commit order, stock, key, audit, and outbox
        P-->>U: Commit confirmed
    else Invalid or conflicting request
        U->>P: Roll back any open write transaction
    end
    U-->>A: Committed result or rejection
    A-->>B: Order result or API error
```

## Synchronous and asynchronous work

**Synchronous** requests include sign-in, permission changes, catalog and inventory reads, inventory adjustments, order creation, confirmation, and cancellation. The caller waits for the authoritative result. HTTP handlers can use C# `async`/`await` for I/O while preserving this request/response behavior. A broker outage does not block a valid database-backed order command.

**Asynchronous** work includes expiry discovery, dispatch of committed outbox rows, and consumer processing. The Worker polls pending orders due by database time and processes each eligible order through the same guarded transition. A candidate can become terminal between discovery and processing, so the transaction checks again under lock. Initial reservation lifetime is 15 minutes. With healthy dependencies and an active Worker, the release target is visibility within 60 seconds of the deadline. Until expiry commits, the overdue order remains pending and its stock is still reserved.

```mermaid
sequenceDiagram
    participant P as PostgreSQL
    participant W as Worker publisher
    participant R as RabbitMQ
    participant C as Worker consumer
    W->>P: Claim eligible outbox batch
    P-->>W: Commit claims with lease
    W->>R: Publish persistent event with stable ID
    R-->>W: Confirm routed publication
    W->>P: Mark published using claim ownership
    R->>C: Deliver event
    C->>P: Commit processing result and event receipt
    P-->>C: Commit confirmed or receipt already exists
    C-->>R: Acknowledge delivery
```

Claim small outbox batches in a short transaction, with an expiring lease so multiple replicas can make progress without holding database locks during network I/O. Publish to durable, bound queues with persistent messages and publisher confirms. Treat an unroutable return as failure even if the broker confirms receipt. An expired claim can be retried with the same event ID, including if a broker confirmation arrives just before a process dies. Consumers use manual acknowledgments, stable IDs, and a unique inbox receipt to make repeated deliveries harmless. The initial consumer records a durable processing result and needs no inventory write permissions through its handler. Event envelopes carry a type, schema version, ID, occurrence time, and relevant order/store references. Consumers cannot assume global ordering. Use bounded backoff for transient errors and quarantine invalid or persistently failing messages for review. [RabbitMQ confirms and acknowledgments](https://www.rabbitmq.com/docs/confirms)

## Failure behavior

| Failure | Result and recovery |
| --- | --- |
| Invalid input, insufficient stock, or authorization denied | Return a scoped error. No business mutation commits. Keep a rejected cart available to correct. |
| Lock timeout, deadlock, or interrupted pre-commit write | Roll back all effects. A bounded retry can restart the complete transaction for a confirmed transient rollback. On a lost response or ambiguous commit, resolve via a create key or recorded terminal state. Do not automatically resubmit a stock adjustment with an unknown outcome. |
| PostgreSQL unavailable | No authoritative reads or successful writes. Report a service error instead of zero stock. API readiness fails while liveness stays healthy if the process responds. Worker retries after backoff. |
| RabbitMQ unavailable or publish outcome uncertain | Stock writes keep committing with outbox events. Dispatch retries with the same event IDs. Consumer deduplication handles a duplicate after publication succeeds but before the outbox is marked. |
| Worker restarts or an expiry attempt loses a race | Discover overdue rows on restart and reclaim expired outbox leases. A committed terminal state remains final. Retry rechecks state before moving any stock. |
| Consumer stops before acknowledgment | The broker can redeliver. An uncommitted processing result is retried. An existing committed receipt makes redelivery a no-op before acknowledgment. |
| Redis unavailable if caching is added | Serve the allowed read from PostgreSQL. Order creation and authorization remain independent of the cache. |

## Deployment and verification

- **Local** — Run PostgreSQL and RabbitMQ through Docker Compose. Run the .NET 10 hosts and Vite locally. Use a Vite development proxy for the same relative API path as deployment. Document environment variables, local user secrets, migration steps, and reproducible demo data.
- **Azure** — Deploy a public HTTPS UI host that serves the built frontend and proxies API paths to an internally reachable API app. Deploy the Worker without public ingress and keep at least one Worker replica active so expiry progresses when no browser is connected. Keep the database and broker private. Use separately scoped runtime and migration credentials, deployment secret references, and a deliberate migration step before traffic promotion. Revisions must be compatible with the deployed database schema and event version during an overlap. [Azure Container Apps ingress](https://learn.microsoft.com/en-us/azure/container-apps/ingress)
- **Security and telemetry** — Use server-enforced role and store checks, terse health responses, allowlisted OpenTelemetry fields, and scoped access to audit history. Correlate request, order, and event IDs in logs/traces. Measure latency, conflict and error rates, expiry lag, oldest unpublished event age, and delivery retries. API readiness reflects PostgreSQL access. Track broker and Worker health separately. Identity provider and session transport remain open under the threat model.
- **Release checks** — GitHub Actions builds and checks formatting for the .NET and frontend projects. Use xUnit for domain rules, Testcontainers with real PostgreSQL and RabbitMQ for races and delivery failures, Playwright for role-scoped browser workflows, and k6 for the non-functional workload. Run a deployment smoke test for UI, API, Worker expiry, and event processing against a release candidate. Evidence and pass thresholds are defined in the non-functional requirements.
