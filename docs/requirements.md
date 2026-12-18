# RetailFlow v1.0 requirements

## Product problem

Store staff need to know what stock they can promise and what they have already reserved. When several staff members take orders or adjust stock at the same time, manually reconciled counts can lead to overselling, duplicate orders, and reservations that continue to block stock after an order is abandoned. RetailFlow gives a fictional retail chain one place to manage inventory and orders across stores, with a record of who changed stock and why.

## Target users

| User | Responsibilities in v1.0 |
| --- | --- |
| Store associate | View inventory and orders at assigned stores, create orders, and confirm or cancel pending orders. |
| Store manager | Perform associate workflows, record stock receipts and corrections, and review inventory history at assigned stores. |
| Operations administrator | Provision staff access, maintain store assignments, and review inventory, orders, and inventory history across stores. |

## Business goals

- Prevent RetailFlow from accepting an order that exceeds available stock at its store.
- Give staff a current view of on-hand, reserved, and available quantities for each store and SKU.
- Release abandoned reservations automatically and make each stock change traceable to its cause.
- Let staff retry interrupted requests safely and let operations recover from temporary messaging failures.

## Scope assumptions

- RetailFlow serves one retail chain. Each order belongs to one store and contains one or more distinct SKUs in positive whole-unit quantities. Order lines record USD unit prices and quantities at creation, and the order total uses those snapshots.
- Stores and the product catalog are provisioned from controlled data for v1.0. Staff sign in to a browser app. The application ships with a reproducible demo dataset containing at least two stores, three SKUs, and accounts that exercise each role.
- Confirmation represents fulfillment and deducts units from on-hand stock. Unconfirmed orders reserve stock for 15 minutes by default. The deployment can configure the duration for new orders. Each order retains its original expiry timestamp. Timings and performance targets below are release targets for the portfolio deployment.

## Supported workflows

| Workflow | Expected result |
| --- | --- |
| Sign in and select a store | Staff can open stores in their assigned scope and see the workflows their role permits. |
| Look up stock | Staff can find a SKU and see on-hand, reserved, and available units for the selected store. |
| Receive or correct stock | A manager enters a quantity change and reason. Valid changes appear in inventory history and the updated balance is shown. |
| Reserve an order | An associate submits a cart for one store. A successful order is pending with all lines reserved and an expiry timestamp. If any line fails, the cart remains available to correct and no stock is reserved. |
| Confirm, cancel, or expire an order | Confirmation fulfills a pending order. Cancellation releases its stock. A background worker expires overdue pending orders and releases their stock. |
| Review order and inventory history | Staff can find orders by store and status. Managers and operations administrators can trace stock changes to an adjustment or order. |

## Must-have functional requirements

| ID | Requirement |
| --- | --- |
| FR-01 | Require staff authentication and enforce role and store access on the server for every protected read and write. Operations administrators can provision accounts and assign store access through an administrative workflow. |
| FR-02 | The API and UI show store-specific inventory by SKU with `on_hand`, `reserved`, and `available`. The product catalog stores unit prices in USD. PostgreSQL is the source of truth. Every committed balance satisfies `on_hand >= 0`, `reserved >= 0`, `reserved <= on_hand`, and `available = on_hand - reserved`. |
| FR-03 | Managers can post stock receipts and signed corrections with a reason. An adjustment changes on-hand stock only and is rejected if the resulting on-hand quantity would be below reserved quantity. Each successful adjustment records its store, SKU, quantity change, reason, actor, and timestamp. |
| FR-04 | Order creation validates the store, SKUs, distinct lines, and quantities. It creates the pending order and reserves every line in one PostgreSQL transaction. A validation error, insufficient stock, or transaction failure leaves no persisted order and no reservation or outbox event from that attempt. Concurrent orders and adjustments must preserve FR-02. |
| FR-05 | Order creation requires an idempotency key scoped to the authenticated actor and create operation. With the same key, store, and equivalent order lines, retries return the original order ID and never reserve twice, including after a lost response. Reusing the key with different order lines returns HTTP `409`. The successful key remains bound to the order while the order is retained. |
| FR-06 | Orders transition from `Reserved` to exactly one terminal status, `Confirmed`, `Cancelled`, or `Expired`. Confirmation reduces on-hand and reserved by the ordered quantity. Cancellation and expiry reduce reserved only. Once the stored expiry time is reached, neither confirmation nor cancellation can win and the order is eligible for expiry. A repeat of a completed action returns the recorded status without another stock change, audit entry, or event. A conflicting action returns HTTP `409`. |
| FR-07 | The Worker finds and expires overdue pending orders by their stored expiry timestamps, including orders missed during downtime. Concurrent workers, retries, and races with manual actions produce at most one terminal transition and its stock effects. |
| FR-08 | Each successful stock adjustment, order creation, or terminal order transition commits the business change, its audit history, and one logical outbox event in the same PostgreSQL transaction. A rollback persists none of those effects. |
| FR-09 | The Worker publishes persisted outbox events to RabbitMQ and retries after transient failures. It marks an event as published only after broker confirmation. At least one consumer records processed events durably and deduplicates by stable event ID. It acknowledges delivery only after its processing result and deduplication record are committed together. |
| FR-10 | The UI supports the listed staff workflows and shows actionable feedback for invalid requests, insufficient stock, and order conflicts. Staff can find orders by store and status and inspect order details. Inventory history for managers and operations administrators identifies the actor or Worker, timestamp, store, SKU, quantity changes, and adjustment reason or related order. Publish an OpenAPI contract describing request fields, authorization, and error responses. |

## Must-have non-functional requirements

| ID | Requirement |
| --- | --- |
| NFR-01 | Keep Domain, Application, Infrastructure, and ASP.NET Core Web API in a modular monolith. Run the .NET Worker separately for expiry and messaging. Use C# on .NET 10, EF Core 10 with PostgreSQL, RabbitMQ, and a React + TypeScript + Vite staff UI. |
| NFR-02 | Use Docker Compose for local PostgreSQL and RabbitMQ, GitHub Actions for automated verification, and Azure Container Apps for the API, UI, and Worker deployment. Provide repeatable environment setup and database migration instructions. |
| NFR-03 | Serve the deployed web UI and API over HTTPS, keep database and broker access private, and supply credentials through environment configuration or secret stores. Keep live secrets out of version control, logs, and telemetry. Record the actor and outcome of access changes. |
| NFR-04 | Use structured logs and OpenTelemetry for request latency and errors, Worker expiry and publishing outcomes, and outbox backlog age. Operators can correlate an order change with its outbox event and consumer processing using identifiers. Provide separate liveness and readiness signals for the API. |
| NFR-05 | Test business rules with xUnit, database and messaging behavior with xUnit and Testcontainers running real PostgreSQL and RabbitMQ, and browser workflows with Playwright. Use k6 to measure release performance. |
| NFR-06 | In a recorded deployment test with at least 10 stores, 1,000 SKUs, 10,000 inventory rows, and 10,000 existing orders, sustain 20 API requests per second for 10 minutes. Use an 80% single-SKU inventory-read and 20% two-line order-create mix. Give each order a distinct idempotency key and seed enough stock for valid carts. Target p95 latency of at most 300 ms for inventory reads and 750 ms for order creation, with fewer than 1% unexpected failures across the run. |
| NFR-07 | With healthy dependencies and a running Worker, expire overdue orders and make their released stock visible within 60 seconds of the stored expiry time. Following a simulated two-minute RabbitMQ outage with up to 100 queued events, publish and process the entire backlog within two minutes of broker recovery. |

## Optional extensions

- Low-stock alerts and reorder suggestions.
- Barcode scanning, bulk catalog import, and sales or inventory dashboards.
- Redis-backed caching for non-authoritative reads if load tests show a bottleneck and a freshness policy is defined. Reservation and stock decisions continue to use PostgreSQL.

## Exclusions

- Customer accounts or storefronts, payments, promotions, taxes, shipping, returns, refunds, and exchanges.
- Inter-store transfers, split fulfillment, backorders, and partial order confirmation or cancellation.
- Supplier purchasing, ERP or point-of-sale integration, and multi-tenant operation across independent retail chains.

## Release acceptance criteria

Every row is required for the v1.0 release. Record test results and deployment evidence against these criteria.

| ID | Release check | Pass condition |
| --- | --- | --- |
| AC-01 | Access control (FR-01, FR-10, NFR-03) | An administrator provisions an associate and assigns one store. API tests cover unauthenticated requests, a client changing the store in a request, and each role on allowed and forbidden operations. Unauthenticated requests return `401`. Authenticated requests to known stores outside their scope or operations outside their role return `403`. Revoking a store assignment removes access on the next protected request. The access change record identifies the actor and outcome. |
| AC-02 | Inventory and adjustment boundaries (FR-02, FR-03) | Against PostgreSQL, reserving all available units yields zero available. A correction that sets on-hand equal to reserved succeeds, while a one-unit-lower correction fails without changing the balance or history. The database rejects writes that would violate its balance constraints. |
| AC-03 | Cart validation, atomicity, and concurrency (FR-02, FR-04, FR-08) | A valid two-line order reserves both lines. An unknown SKU, duplicate SKU, or non-positive quantity is rejected. A cart with a shortage on its second line leaves both balances, order count, audit history, and outbox count unchanged. With 10 units available and 20 concurrent independent one-unit requests to one SKU, exactly 10 orders succeed and stock ends at zero available. A concurrent downward correction and reservation also preserve all invariants. |
| AC-04 | Order retries (FR-05) | Ten concurrent equivalent submissions using the same scoped key produce one persisted order, one set of reservations, and one creation event. A retry after the original commit returns the same order ID. A different cart using the same scoped key returns `409` without a second order. |
| AC-05 | Terminal transitions and expiry (FR-06, FR-07, NFR-07) | Separate tests verify the exact stock deltas for confirm, cancel, and expiry. Concurrent confirmation and cancellation produce one terminal transition. At the expiry boundary, confirmation and cancellation are rejected and expiry succeeds. Racing or repeating terminal actions creates only one terminal audit change and outbox event. With healthy dependencies, released stock is visible within 60 seconds of expiry. After a Worker restart, overdue pending orders are processed. |
| AC-06 | Transactional event delivery (FR-08, FR-09, NFR-07) | An injected persistence failure before commit leaves no business or audit change and no outbox event. With RabbitMQ unavailable for two minutes, valid business changes still commit with their outbox events. Once the broker returns, the consumer processes all events in a backlog of up to 100 within two minutes. Forced redelivery of the same event creates one durable processing result. |
| AC-07 | Browser workflows and API contract (FR-01 through FR-07, FR-10) | Playwright verifies sign-in, store selection, inventory lookup, a manager's adjustment and history, and an associate's create, confirm, and cancel flows. It verifies that a rejected cart shows actionable feedback and that order details show the recorded status. OpenAPI covers the released endpoints and matches observed success and failure responses. |
| AC-08 | Local setup and release deployment (NFR-01 through NFR-05) | A clean checkout boots locally using the documented setup and migrations. GitHub Actions passes build and automated tests. On Azure Container Apps, the HTTPS UI and API pass a smoke test, the Worker handles expiry and event delivery, and the database and broker are private. Interrupting the API's database connection makes readiness fail while liveness stays healthy. Deployment configuration uses secret references, and an operator can trace one order through publication and consumption. |
| AC-09 | Load test (NFR-06) | A saved k6 report records the specified dataset, request mix, rate, duration, environment, p95 latencies, and unexpected failure rate. Both latency thresholds and the failure-rate target are met. |
