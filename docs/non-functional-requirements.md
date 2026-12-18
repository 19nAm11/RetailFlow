# RetailFlow v1.0 non-functional requirements

This document turns the [product requirements](requirements.md) and [business rules](business-rules.md) into verification criteria. All measurements below are release criteria for the portfolio environment. Hardware capacity and production availability commitments are outside this baseline.

## How to read the release criteria

- **Hard requirements** apply under normal operation, concurrency, retries, and the failure cases below. Zero violations are allowed. A performance result cannot compensate for a correctness or security violation.
- **Service targets** apply under their stated workload and dependency conditions. A missed target fails the corresponding release check. It never permits an invalid write, premature acknowledgment, or unauthorized response.
- **Operational gates** verify maintainability, telemetry, and deployment. Each gate requires test output or recorded deployment evidence for the release under review.

## Initial workload assumptions

| Dimension | Baseline |
| --- | --- |
| Dataset | One fictional chain with at least 10 stores, 1,000 SKUs, 10,000 store/SKU inventory rows, and 10,000 existing orders. Seed enough available stock to satisfy every valid benchmark cart. |
| Request mix | Authenticated API traffic over HTTPS. 80% single-SKU inventory reads and 20% valid two-line order creates. Distribute requests across the seeded stores and SKUs. Each create uses a distinct idempotency key. |
| Offered load | 20 requests per second at a constant arrival rate for 10 measured minutes after warm-up. Expect 12,000 scheduled requests, with 9,600 reads and 2,400 creates. Record the actual mix, completed requests, and dropped iterations. |
| Environment | Record release revision, Azure region, Container Apps resources and replica settings, PostgreSQL and RabbitMQ configuration, load-generator location, and client timeouts. Run the API and Worker with healthy dependencies. Reset the dataset before each measured run. |
| Targeted tests | Run last-unit contention, duplicate submissions, expiry bursts, and fault injection separately. The baseline request mix measures ordinary API traffic. The targeted tests exercise races and recovery with controlled inputs. |

## Hard requirements for correctness, reliability, and security

| ID | Hard requirement | Verification and pass condition |
| --- | --- | --- |
| COR-01 | Every committed store/SKU balance satisfies `0 <= reserved <= on_hand` and `available = on_hand - reserved`. A store's reserved units equal the sum of that store's pending order quantities by SKU, including overdue orders awaiting expiry. | Use xUnit for boundary calculations and xUnit with Testcontainers PostgreSQL for writes and reconciliation. Attempt invalid direct balance writes, reserve the last unit, and race a correction against a reservation. Assert zero invalid balances and zero reconciliation mismatches after each scenario. |
| COR-02 | Creation reserves every line or none. Confirm, cancel, and expire apply their stock deltas to every line atomically with the order, audit history, and a single logical outbox event. A successful stock adjustment also commits its balance, audit history, and outbox event together. | Against PostgreSQL, reject a cart whose second line is short. Inject a failure after an initial write and before commit for each mutation type. Assert zero persisted effects on rollback. With 10 available units and 20 independent concurrent one-unit orders, exactly 10 succeed and available ends at zero. |
| COR-03 | One actor/operation/idempotency key identifies at most one successful create. Equivalent retries return the same order ID, and different carts under the same successful key receive `409`. Each order has at most one terminal transition and its stock effects. | Submit 10 equivalent creates concurrently, simulate losing the original response, and retry with matching and changed carts. Race confirmation against cancellation and expiry. Check the exact expiry boundary and assert one terminal change with the correct quantity deltas, audit history, and event. |
| REL-01 | A committed mutation remains durable through API or Worker restarts and a broker outage. An uncommitted mutation has no durable business effect. Orders still pending when the Worker restarts remain eligible for expiry. | After a successful commit, stop and restart the process and reconcile orders, balances, audit, and outbox from PostgreSQL. Also force pre-commit failure and restart the Worker after the expiry deadline. Verify zero missing committed writes, zero partial writes, and eventual release after recovery. |
| REL-02 | RabbitMQ delivery can repeat. The publisher records success only after broker confirmation. The consumer acknowledges only after committing its processing result and deduplication record together. | Interrupt publication before broker confirmation and after confirmation but before recording success. Interrupt consumption after commit but before acknowledgment. With PostgreSQL and RabbitMQ containers, verify redelivery where applicable, zero lost logical events, and exactly one durable processing result per event ID. |
| SEC-01 | The API authenticates every protected request and enforces role and store scope on every read and write, including idempotent replays. Revoked store access takes effect on the next protected request. | Run positive and negative integration cases for Admin, Store Staff permissions, and Viewer as specified in the [user stories](user-stories.md). Verify `401` for unauthenticated requests, `403` for authenticated requests outside allowed role or known store scope, and zero protected data disclosures or writes. Verify an access change has a durable actor and outcome. |
| SEC-02 | The deployed UI and API serve application data over HTTPS. Database and broker access stays private. Credentials come from environment configuration, local user secrets, or deployment secret references. Live secret values never appear in version control, logs, or traces. | Check Azure ingress and attempt database and broker access from outside the authorized network. Verify that plain HTTP is rejected or redirects to HTTPS before protected content is returned. Run secret scanning in CI and exercise authentication and connection failures with test canary credentials. Verify zero canary values in collected logs and traces. |

## Service targets

| ID | Target | Verification and pass condition |
| --- | --- | --- |
| PERF-01 | At the baseline load, p95 client-observed request latency is at most **300 ms** for inventory reads and **750 ms** for order creation. Unexpected failures stay **below 1%** across the run. | Run k6 with the specified arrival rate and separately tag both operations. Report latency percentiles, scheduled and completed requests, HTTP outcomes, timeouts, and dropped iterations. Fail a run with dropped iterations because it did not sustain the offered load. Otherwise compare each p95 and the aggregate failure rate to the thresholds. |
| REL-T01 | With healthy dependencies and an active Worker, overdue reservations are released and visible within **60 seconds** of their stored expiry. | Use a proposed initial burst of 100 orders expiring together. Poll inventory and order reads at least once per second. Record the UTC deadline and first observed successful read for each release. Every order must meet the target. |
| REL-T02 | Following a **two-minute RabbitMQ outage** with up to **100 queued outbox events**, the full backlog is published and durably processed within **two minutes** of broker recovery. | Interrupt a reachable broker, commit valid business changes during the outage, and verify the outbox backlog in PostgreSQL. Start timing when the broker accepts a probe connection and publish. At two minutes, verify a processing result for every expected event ID and no unpublished events from the test batch. |

For PERF-01, measure client-observed duration from request start through response completion. Calculate the unexpected failure rate as failed attempts divided by issued requests. For the baseline's valid operations, count timeouts, transport errors, unexpected HTTP responses including `429` or `5xx`, and invalid success responses as failures. Intentional validation and conflict responses belong in the separate scenario tests. Record any requests that complete after the measurement window with their original attempt so the count reconciles.

## Acceptable failure behavior

| Failure or contention | Required behavior | Verification |
| --- | --- | --- |
| Invalid cart, insufficient stock, stale terminal action, or unauthorized request | Surface the appropriate validation, conflict, or authorization outcome. Leave business state unchanged for the rejected attempt. | API scenario tests assert the response contract and compare persisted state before and after. Playwright checks that errors are visible and that a rejected cart can be corrected. |
| PostgreSQL unavailable | Fail affected commands without reporting success. Reads that cannot be verified return a service error rather than zero stock. API readiness fails while liveness stays healthy if the process is still responsive. | Interrupt database connectivity. Exercise an inventory read and order write, observe both health signals, reconnect, and confirm no false or partial success occurred. |
| RabbitMQ unavailable | Accept valid database-backed mutations if PostgreSQL is healthy. Keep their events in the outbox and retry publication. | Run the REL-T02 outage scenario and verify event IDs are persisted before recovery. |
| Worker unavailable at expiry | Keep overdue pending stock reserved and reject late confirmation and cancellation. Release expired reservations after restart. | Pause the Worker across a known expiry deadline. Verify held stock and `409` responses, restart the Worker, and reconcile the released quantities and terminal events. |
| Client loses response after order commit | Retry creation with the original key or replay the same terminal action. Recover the recorded outcome without repeating a stock movement. | Drop the response after commit and verify the replay and persisted state under COR-03. |

## Maintainability, observability, and deployment gates

| ID | Gate | Verification and pass condition |
| --- | --- | --- |
| MNT-01 | Keep the modular monolith's Domain, Application, Infrastructure, and API boundaries explicit. Domain has no references to application hosts, EF Core, or RabbitMQ. The .NET Worker runs separately and remains outside the API's dependency graph. | Check resolved project references and Domain package dependencies in CI. Require a clean dependency check and a successful .NET 10 solution build. Keep the architecture, API contract, and setup guidance aligned with the release. |
| MNT-02 | GitHub Actions verifies formatting, backend and frontend builds, xUnit unit tests, Testcontainers integration tests with PostgreSQL and RabbitMQ, and Playwright smoke flows. Real PostgreSQL tests provide transaction and concurrency evidence. | From a clean checkout, run CI and retain build and test results. All required jobs must pass. Any skipped required suite or zero discovered tests in a required suite fails the gate. |
| OBS-01 | Structured logs and OpenTelemetry expose the signals below. An operator can correlate a sampled order through its API request, committed business action, outbox event, and consumer processing result. API liveness and readiness are distinct. | In a deployment smoke run, create an order, observe expiry or confirmation, and follow one event through consumption. During a database interruption, verify the two health signals behave as specified. Confirm metric changes during the outage and recovery scenarios. |
| DEP-01 | A clean checkout can provision PostgreSQL and RabbitMQ with Docker Compose, apply EF Core migrations, and run the API, UI, and Worker using documented setup and secret inputs. | Start from empty local volumes and execute the documented setup. Verify database migration, sign-in, inventory lookup, order creation, and Worker-driven expiry and delivery. Repeat migration on the same database and confirm existing data is preserved. |
| DEP-02 | GitHub Actions records the release revision, image identifiers, and migration status for the API, UI, and Worker deployed to Azure Container Apps. Failed migrations or readiness checks block promotion. | Use a release-candidate deployment to verify clean setup and upgrade from the preceding schema once one exists. Simulate a failed migration and a failed readiness check. Verify traffic reaches the candidate only after the release checks pass. Record a recovery procedure that respects schema compatibility. |

## Metrics and release evidence

| Signal | Metrics or evidence to collect | Use |
| --- | --- | --- |
| API requests | Request count and duration histogram by route template, method, and outcome. Track 4xx and 5xx separately. Save k6 client latency, request count, error rate, offered and achieved rates, and dropped iterations. | Evaluate PERF-01 and distinguish business rejection from application or infrastructure failures. |
| Inventory and database | Reconciliation mismatch count from verification queries, order conflict counts by reason, transaction failures and retries, and connection or lock wait duration. | Verify zero invariant violations and identify contention or database failures. |
| Expiry Worker | Due and processed order counts, oldest overdue pending age, expiry lag from deadline to commit, and time to first visible release during tests. | Evaluate REL-T01 and detect stalled expiry processing. |
| Outbox and consumers | Unpublished count, oldest unpublished age, publish successes and failures, consumer processing successes and failures, duplicate deliveries, and broker recovery-to-drain duration. | Evaluate REL-T02 and detect delayed delivery or duplicate work. |
| Health and deployment | Readiness and liveness outcomes, process restarts, observed CPU and memory, release revision, image identifiers, and migration result. | Diagnose unavailable dependencies and reproduce the deployed test environment. |

Use bounded metric labels such as route template, operation, and outcome. Put request, trace, order, and event identifiers in structured logs or traces to support correlation. Record the release revision, workload settings, k6 results, automated test results, and fault-injection observations with each release decision.
