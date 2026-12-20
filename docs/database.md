# RetailFlow v1.0 PostgreSQL schema

PostgreSQL owns inventory, order state, access assignments, audit history, and messaging records. Application commands in the API and Worker use one database transaction for each business action. This design implements the [architecture](architecture.md), [business rules](business-rules.md), and [non-functional requirements](non-functional-requirements.md). The EF Core migrations implement reference data, access, inventory, orders, stock reservations, idempotency records, the outbox, and consumer receipts.

The [EF Core persistence guide](ef-core.md) covers entity mappings, migrations, and PostgreSQL tests.

## Conventions

- Use one application schema, `snake_case` names, `uuid` IDs, and `timestamptz` instants represented in UTC at application boundaries. Quantities use `integer` whole units. Validate arithmetic against the signed 32-bit range before persisting it, including receipts and corrections at the upper balance limit.
- Columns are `NOT NULL` unless marked nullable. Foreign keys use `ON DELETE RESTRICT` and immediate `ON UPDATE NO ACTION`. Parent changes that would orphan a reference are rejected. Primary keys and stable codes are immutable at the application boundary. Use bounded text and named `CHECK` constraints for statuses and roles. API and database limits must agree.
- The order tables persist the USD price snapshots and totals defined by the order domain. User rows contain authorization data and an external identity reference, with credential handling left to the chosen identity integration.
- Store codes and SKUs are trimmed and uppercased before storage and exact lookup. Preserve order-create keys and external identity references as issued rather than normalizing them as catalog identifiers.
- PK means primary key, FK means foreign key, and UQ means unique constraint. The ERD shows the main paths. The table definitions specify exact composite keys and additional audit references.

## Entity relationship diagram

```mermaid
erDiagram
    direction TB
    USERS ||--o{ STORE_MEMBERSHIPS : holds
    STORES ||--o{ STORE_MEMBERSHIPS : scopes
    USERS ||--o{ ACCESS_AUDIT : initiates
    STORES ||--o{ INVENTORY : holds
    PRODUCTS ||--o{ INVENTORY : identifies
    STORES ||--o{ ORDERS : fulfills
    USERS ||--o{ ORDERS : creates
    ORDERS ||--o{ ORDER_EVENTS : records
    USERS o|--o{ ORDER_EVENTS : initiates
    ORDERS ||--|{ ORDER_ITEMS : contains
    INVENTORY ||--o{ ORDER_ITEMS : supplies
    ORDER_ITEMS ||--|| STOCK_RESERVATIONS : reserves
    INVENTORY ||--o{ INVENTORY_MOVEMENTS : records
    ORDER_ITEMS o|--o{ INVENTORY_MOVEMENTS : explains
    ORDERS ||--|| IDEMPOTENCY_RECORDS : binds
    STORES ||--o{ OUTBOX_EVENTS : scopes
    ORDERS o|--o{ OUTBOX_EVENTS : produces
    OUTBOX_EVENTS o|--o{ INVENTORY_MOVEMENTS : groups
    OUTBOX_EVENTS ||..o{ PROCESSED_MESSAGES : delivers
```

The `PROCESSED_MESSAGES` relationship is logical by event ID and supports independent consumer retention. Optional movement links preserve earlier rows that were recorded before order and outbox links existed. The command transaction creates the required order lines, reservation links, idempotency binding, outbox event, and movements for each relevant business action.

## Tables and keys

### Reference data and access

| Table | Columns and keys | Constraints |
| --- | --- | --- |
| `stores` | `id uuid` PK, `code varchar(64)` UQ, `name varchar(200)`, `city varchar(100)`, nullable `region varchar(100)`, `country_code varchar(2)`, `is_active boolean`, `created_at timestamptz`, `updated_at timestamptz` | Stable nonempty ID and normalized code. Codes remain unique across active and inactive stores. New stores start active. Require a nonblank name and city, a two-letter uppercase country code, and `updated_at >= created_at`. |
| `products` | `id uuid` PK, `sku varchar(64)` UQ, `name varchar(200)`, nullable `description varchar(1000)`, `unit_price numeric`, `currency varchar(3)`, `is_active boolean`, `created_at timestamptz`, `updated_at timestamptz` | Stable ID and SKU, nonblank name, USD currency, unit price from 0 to 9,999,999,999.99 in whole cents, and `updated_at >= created_at`. Active and inactive products share one SKU namespace. |
| `users` | `id uuid` PK, `identity_issuer varchar(512)`, `identity_subject varchar(255)`, `is_admin boolean`, `created_at timestamptz`, nullable `disabled_at timestamptz` | Nonblank, case-sensitive `(identity_issuer, identity_subject)` is unique. Use the subject from the verified issuer. Require `disabled_at >= created_at` when set. Store writes depend on store grants. Disabled accounts have no protected access. |
| `pending_user_access` | `user_id uuid` PK and restricted FK to `users` | Invitation accepted, awaiting administrative approval. Existing accounts receive no marker. The first administrative store grant removes the marker atomically. |
| `store_memberships` | `user_id uuid` FK to `users`, `store_id uuid` FK to `stores`, `role varchar(16)`, `granted_at timestamptz`, nullable `revoked_at timestamptz`. PK `(user_id, store_id)` | One record per user/store pair, including revoked records. Roles are `viewer`, `associate`, and `manager`. A grant contributes permissions while unrevoked and both the account and store are enabled. Enforce `revoked_at >= granted_at` when set. Changing or reactivating a membership writes a new audit record. |
| `access_audit` | `id uuid` PK, `actor_user_id uuid` FK to `users`, `target_user_id uuid` FK to `users`, nullable `store_id uuid` FK to `stores`, `action varchar(32)`, `outcome varchar(16)`, `details jsonb`, `occurred_at timestamptz` | Append-only. Actions and outcomes must be nonblank, `details` must be a JSON object, and actions beginning with `membership.` require a store. Store bounded authorization details and exclude credentials and raw request content. |

Store codes start with an ASCII letter or digit and can also contain hyphens and underscores after the first character. Store location consists of city, optional region, and country code. Store details exclude street addresses and personal contact information. Store details are trimmed, and the domain rejects embedded control characters. Changes to details or active status update the UTC audit timestamp. Repeating the same values preserves it.

Disabling a store retains its memberships. An enabled Admin with valid MFA assurance can read historical data for a disabled store. Staff writes at any store require an effective membership at an active store. [Authorization contract](api-contract.md#authentication-and-authorization)

Product PATCH uses the PostgreSQL row version to detect overlapping catalog edits. Before inserting an order line, reservation link, or `reserve` movement, a trigger locks the referenced product row with `FOR SHARE` and rejects inactive products with `ck_product_active_for_reservation`. This lock conflicts with the update that deactivates the product and lasts through the order transaction. Capture current prices under the same product locks when creating orders. Previously persisted order lines and totals provide immutable price history. [Product lifecycle](business-rules.md#product-lifecycle)

The product domain trims SKU, name, and description, uppercases the SKU, rejects blank SKUs and names, and rejects embedded control characters in SKUs and names. A blank description is stored as null. New products start active, with both audit timestamps set to the creation time. Changes to product details, price, or active status advance `updated_at` without changing the ID or SKU. Product currency is fixed to USD for v1.0. PostgreSQL uses `numeric` with a check constraint so direct writes with fractional cents fail before any rounding. [PostgreSQL numeric types](https://www.postgresql.org/docs/current/datatype-numeric.html)

### Inventory, orders, and reservations

| Table | Columns and keys | Constraints |
| --- | --- | --- |
| `inventory` | `store_id uuid` FK to `stores`, `product_id uuid` FK to `products`, `on_hand integer`, `reserved integer`, `reorder_threshold integer`, `updated_at timestamptz`. PK `(store_id, product_id)` | Quantities and reorder threshold default to zero and must be nonnegative. Enforce `reserved <= on_hand`. Calculate `available = on_hand - reserved` at read time. A store/SKU with no balance presents zero units and cannot satisfy a reservation. |
| `orders` | `id uuid` PK, `store_id uuid` FK to `stores`, `created_by_user_id uuid` FK to `users`, `status varchar(16)`, `currency varchar(3)`, `total_amount numeric`, `created_at timestamptz`, `expires_at timestamptz`, nullable `closed_at timestamptz`, nullable `closed_by_user_id uuid` FK to `users`. UQ `(id, store_id)` and `(id, store_id, created_by_user_id)`. | Currency is USD. Total equals the sum of its line totals in whole cents, from zero through 9,999,999,999,999,999.99. Status is `pending`, `confirmed`, `cancelled`, or `expired`. `expires_at > created_at`. Pending has no closure time or actor. Confirmed/cancelled require a user and `created_at <= closed_at < expires_at`. Expired has no closing user and requires `closed_at >= expires_at`. `closed_at` records the database decision instant. Expiry is attributable to the Worker in movement history. |
| `order_items` | `order_id uuid`, `product_id uuid`, `store_id uuid`, `quantity integer`, `unit_price numeric`. PK `(order_id, product_id)`. FK `(order_id, store_id)` to `orders(id, store_id)` and `(store_id, product_id)` to `inventory`. UQ `(order_id, store_id, product_id)` for movement references. | Require `quantity > 0` and a USD unit price from zero through 9,999,999,999.99 in whole cents. Calculate each line total as quantity times the snapshotted unit price. A SKU appears once per order. Composite FKs enforce that the line uses inventory from its order's store. Items are immutable after creation. |
| `stock_reservations` | `order_id uuid`, `store_id uuid`, `product_id uuid`. PK `(order_id, product_id)`. FK `(order_id, store_id)` to `orders`, `(order_id, store_id, product_id)` to `order_items`, and `(store_id, product_id)` to `inventory`. | One reservation per order item. The immutable order item supplies the positive quantity. The order supplies the reservation time, deadline, closure time, and state. Only pending orders can acquire a reservation. The reservation row is retained for history. |
| `idempotency_records` | `actor_user_id uuid` FK to `users`, `store_id uuid` FK to `stores`, `operation varchar(64)`, `idempotency_key varchar(128)`, `request_hash bytea`, `is_legacy_store_binding boolean`, `status varchar(16)`, `created_at timestamptz`, nullable `completed_at timestamptz`, nullable `response_status integer`, nullable `response_body text`, nullable `order_id uuid`. PK `(actor_user_id, store_id, operation, idempotency_key)`. UQ and FK `(order_id, store_id, actor_user_id)` to `orders(id, store_id, created_by_user_id)`. | The case-sensitive key identifies one operation in the authenticated actor's store scope. The request hash is a 32-byte SHA-256 digest. A `processing` claim must become `completed` in its transaction. Completed results are immutable. An order create records its `201` result and original order reference. Other operations can store a successful status and up to 64 KiB of JSON response text. |

Stock writes lock an existing balance for the requested pair with `FOR NO KEY UPDATE`. A missing pair is inserted with `ON CONFLICT ON CONSTRAINT pk_inventory DO NOTHING` in the adjustment transaction. A separate Read Committed statement then locks the row, including a row committed by a concurrent initializer, and the write applies its delta to the current balance. The composite primary key allows one balance per pair. [Inventory write concurrency and tests](adr/0003-database-level-concurrency-control.md#inventory-writes)

Order closure is the single state transition for all of its reservations. EF Core maps the domain's `Reserved` state to the existing PostgreSQL `pending` value, which is used by current rows, lifecycle triggers, and the expiry index. Commands apply stock changes and record movement history only when the order transition succeeds. They save these effects with the order in the same transaction. The order's concurrency token rejects a stale second closure. PostgreSQL protects the original deadline, terminal status, item quantities, and reservation links against direct edits.

PostgreSQL allows new order items and reservation links only in the transaction that inserts their order. Orders already present when this guard is applied stay sealed. The migration preserves their existing items and links.

#### Order event history

`order_events` is the append-only business record returned by the order events API. Its primary key `(order_id, sequence)` supports ordered lookup and permits one reserved event and one terminal event per order. Each row stores the canonical event type, UTC decision time, correlation ID, and either the local actor user ID or the Worker process name. The order and optional actor foreign keys restrict deletion. The actor index supports the user reference check. New events require a correlation ID, and a deferred trigger validates their status, timestamp, and actor against the order at commit.

The event history commits with the order, reservations, movements, and outbox entry. The technical `outbox_events` table holds message payloads, dispatch attempts, claims, and publication state for asynchronous delivery. Business history has independent retention and no outbox foreign key. Updating or purging an eligible outbox row leaves the order history intact.

The migration reconstructs existing histories from order timestamps and actors. It recovers correlation IDs from valid retained outbox payloads or matching movement records and preserves a null when the original value is unavailable. Legacy `order.created` envelopes map to the history event `order.reserved`. Apply the migration and switch both order-writing hosts together so they begin appending history immediately after the backfill. [Order events API](api-contract.md#orders)

The PostgreSQL tests exercise equal-timestamp ordering, actor attribution, authorization, append-only enforcement, and legacy backfill. They verify that dispatch updates and deletion of an eligible published envelope leave business history intact. The development seed was run twice on a migrated PostgreSQL 19.0 database and retained exactly two reserved events, one confirmed event, and one cancelled event. [API tests](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.OrderEventHistory.cs), [persistence tests](../tests/RetailFlow.IntegrationTests/OrderEventHistoryPersistenceTests.cs)

Confirmation and cancellation lock the order, check the store under a shared lock, and lock inventory rows in product ID order. Both evaluate the deadline using the database clock after acquiring the locks. They check that every item has a reservation and that each locked balance matches the sum of open reservations for that store and product. Confirmation consumes the reservations and decreases on-hand and reserved stock. Cancellation releases the reservations and decreases reserved stock while keeping on-hand stock constant. The terminal state, balances, movements, and corresponding outbox event commit together.

Both actions use `SELECT ... FOR NO KEY UPDATE` on the same order row in a `READ COMMITTED` transaction. PostgreSQL makes the second action wait and gives it the current row after the first commits. The application rechecks the order status before acquiring inventory locks, so the conflicting action returns `409 order-state-conflict` without applying inventory or audit effects. The [order closure concurrency results](order-closure-concurrency.md) show both lock acquisition orders under test.

The expiry Worker polls the partial index on `(expires_at, id)` for a bounded page of reserved orders. It keeps one PostgreSQL UTC cutoff throughout a sweep and advances by deadline and ID. After the last page, it starts a fresh sweep from the head and can retry skipped or failed orders. New deadlines join the next sweep. The Worker skips order rows locked by another transaction and reads the PostgreSQL clock again after acquiring the order and inventory locks. The order is due at `expires_at <= decision_time`.

Expiry commits one order per transaction. It marks the order expired, releases its reservations by closing the order, and reduces reserved stock while preserving on-hand units. The same commit records a worker-attributed release movement per item and one `order.expired` outbox event. Expiry can release stock at disabled stores. A retry that finds the order already expired has no further effect.

### Movements and messaging

| Table | Columns and keys | Constraints |
| --- | --- | --- |
| `inventory_movements` | `id uuid` PK, `store_id uuid`, `product_id uuid`, nullable `order_id uuid`, nullable `event_id uuid`, `kind varchar(16)`, nullable `actor_user_id uuid` FK to `users`, nullable `worker_name varchar(64)`, `correlation_id uuid`, `occurred_at timestamptz`, nullable `reason varchar(500)`, `on_hand_before integer`, `on_hand_after integer`, `reserved_before integer`, `reserved_after integer`. FK `(store_id, product_id)` to `inventory`, `(order_id, store_id, product_id)` to `order_items`, and `(event_id, store_id)` to `outbox_events`. | Append-only. Linked movements must match the event's order and type. An order-linked delta must match the item quantity. Each linked item has at most one reserve movement and one terminal movement. A receipt or correction requires a reason. Exactly one user or worker is recorded. |
| `outbox_events` | `event_id uuid` PK, `aggregate_id uuid`, `store_id uuid` FK to `stores`, nullable `order_id uuid`, `event_type varchar(64)`, `schema_version integer`, `payload jsonb`, `occurred_at timestamptz`, `dispatch_after_at timestamptz`, `attempt_count integer`. Nullable delivery fields are `claim_token uuid`, `claimed_at timestamptz`, `published_at timestamptz`, `quarantined_at timestamptz`, and `last_error_code varchar(64)`. UQ `(event_id, store_id)`. FK `(order_id, store_id)` to `orders(id, store_id)`. | `occurred_at` records event creation. The event ID, aggregate, type, version, payload, and creation time form an immutable envelope. Order events use their order ID as the aggregate ID. Inventory adjustments use their store ID and identify the product in the payload. Require a positive schema version, a JSON object, a nonnegative attempt count, and consistent claim and delivery timestamps. |
| `processed_messages` | `consumer_name varchar(64)`, `event_id uuid`, `event_type varchar(64)`, `schema_version integer`, `processed_at timestamptz`, `result_code varchar(32)`. PK `(consumer_name, event_id)`. | A stable, case-sensitive consumer name scopes the receipt. Each consumer can record one successful outcome per event ID. Receipts reference the event by ID only and have independent retention. |

### Movement checks and outbox mapping

`InventoryBalance.ApplyMovement` derives both snapshots from the tracked balance and stages the movement. A single `SaveChanges` persists the balance and movement together. A concurrent change to the stock or its update time rejects the stale write. PostgreSQL checks the saved quantity changes and blocks updates, deletes, and truncation of movement history.

In the table, `q` is a positive quantity. Pass the event ID for each new business movement and the order ID for order movements. Linked movements require matching inventory, item, and event scope. SQL validates the linked event kind and the order-item quantity. The `release` kind uses user attribution for cancellation and worker attribution for expiry. Existing unlinked rows retain their original snapshots and IDs.

| Movement kind | `Δ on_hand` | `Δ reserved` | Outbox event type |
| --- | ---: | ---: | --- |
| `receipt` | `+q` | `0` | `inventory.adjusted` |
| `correction` | Signed nonzero | `0` | `inventory.adjusted` |
| `reserve` | `0` | `+q` | `order.reserved`, or legacy `order.created` |
| `confirm` | `-q` | `-q` | `order.confirmed` |
| `release` by user | `0` | `-q` | `order.cancelled` |
| `release` by worker | `0` | `-q` | `order.expired` |

An adjustment writes one movement and event. An order action writes one movement for each SKU and shares a single outbox event ID across those movements. Each command validates that the event type, order, and movement kind agree before commit. The outbox payload captures the order's resulting status when applicable. Delivery updates leave the payload and linked history intact.

### Reconciling physical stock adjustments

For each committed receipt or correction, use the returned movement ID and correlation ID to find one movement with its `inventory.adjusted` outbox event. A rejected or rolled-back adjustment contributes no changes to the balance, movement history, or outbox. Automatic retries after a lost commit acknowledgment look up the original movement before applying the delta again. Each separately submitted request is a new adjustment, so a client timeout leaves the outcome uncertain until the caller checks the history.

Reconcile by store and product from a known opening balance. Compare each movement's before and after snapshots and apply its signed deltas to on-hand and reserved quantities. Include order movements when reconciling a period with reservations or fulfillment. Compare the last snapshot and the totals to the balance from the same database snapshot. Movement IDs break ties for API pagination. Equal timestamps can occur, so the page order alone cannot establish commit order within a tie.

Legacy movements may have a null `event_id`, and legacy order-related movements may also lack their `order_id` link. The schema upgrade preserves those rows and their snapshots without backfilling links. An opening balance or a change made outside the audited command path can predate or bypass the recorded movement chain. Treat the first reliable `before` snapshot as a baseline for the covered period. Database constraints validate individual rows and available links. The adjustment tests verify the full chain from a known baseline for the supported write path.

## Indexes

Single-column primary keys support exact resource and event lookups. The following inventory covers the composite guarantees and secondary indexes. A foreign-key support index lets PostgreSQL find dependents when it checks a referenced-row deletion or key update. Equality filters lead the paging indexes, followed by the timestamp and ID used by the cursor. [PostgreSQL multicolumn indexes](https://www.postgresql.org/docs/current/indexes-multicolumn.html)

| Key index | Columns | Purpose |
| --- | --- | --- |
| `uq_stores_code`, `uq_products_sku` | `code`, `sku`, respectively | Exact canonical code or SKU lookups and catalog sort by the same key. |
| `uq_users_identity` | `(identity_issuer, identity_subject)` | Resolve one local account from the exact authenticated provider identity. |
| `pk_store_memberships` | `(user_id, store_id)` | Check a user's store assignment and list memberships by user. Retains uniqueness for revoked grants. |
| `pk_inventory` | `(store_id, product_id)` | Read or lock a store/product balance and restrict history to an existing balance. |
| `uq_orders_store` | `(id, store_id)` | Parent key for store-scoped item, reservation, and event references. |
| `uq_orders_store_creator` | `(id, store_id, created_by_user_id)` | Parent key that binds an idempotent order to its exact creator and store. |
| `pk_order_items`, `pk_stock_reservations` | `(order_id, product_id)` on each table | Fetch lines and reservations by order and enforce one of each per product. |
| `uq_order_items_store` | `(order_id, store_id, product_id)` | Parent key for store-scoped reservations and movements. |
| `pk_idempotency_records` | `(actor_user_id, store_id, operation, idempotency_key)` | Identify each stored binding, including historical store-specific replays. Also covers actor FK checks. |
| `ux_idempotency_records_order_create_scope` | `(actor_user_id, operation, idempotency_key)` for `orders.create` rows outside the historical store bindings | Arbitrate concurrent order creation claims across all stores for the caller. |
| `ux_idempotency_records_order` | `(order_id, store_id, actor_user_id)` | Ensure one successful binding per order and support its composite FK check. Other operations can have a null order ID. |
| `uq_outbox_events_store` | `(event_id, store_id)` | Parent key for movement references to an event in the same store. |
| `pk_processed_messages` | `(consumer_name, event_id)` | Detect duplicate deliveries per consumer while allowing independent consumer receipts. |

| Secondary index | Columns and predicate | Known query or enforcement |
| --- | --- | --- |
| `ix_users_created_history` | `(created_at DESC, id DESC)` | Serve `/admin/users` in cursor order, with an enabled filter applied when requested. |
| `ix_store_memberships_store_id` | `(store_id)` | Store FK checks include revoked memberships. |
| `ix_store_memberships_active_by_store` | `(store_id, user_id)` where `revoked_at IS NULL` | List unrevoked assignments in a store for access administration. |
| `ix_access_audit_actor_user_id`, `ix_access_audit_store_id` | `actor_user_id`, `store_id`, respectively | Find audit references during user and store FK checks. |
| `ix_access_audit_target_history` | `(target_user_id, occurred_at DESC, id DESC)` | Read a user's audit history in cursor order and support target-user FK checks. |
| `ix_inventory_product_id` | `(product_id)` | Product FK checks and locating per-store balances for a product. |
| `ix_orders_created_by_user_id`, `ix_orders_closed_by_user_id` | `created_by_user_id`, `closed_by_user_id`, respectively | Find orders that reference a user as creator or closing actor during FK checks. |
| `ix_orders_store_history` | `(store_id, created_at DESC, id DESC)` | Default store order list and date-range paging. Its leading column covers the store FK check. |
| `ix_orders_store_status_history` | `(store_id, status, created_at DESC, id DESC)` | Store order list filtered by status with date-range paging. |
| `ix_orders_pending_expiry` | `(expires_at, id)` where `status = 'pending'` | Worker query for due orders by deadline and ID. Bind the database-time cutoff separately. |
| `ix_order_items_inventory` | `(store_id, product_id)` | Find order lines that reference a balance during inventory FK checks. |
| `ix_stock_reservations_order_item` | `(order_id, store_id, product_id)` | Support reservation FK checks for both the scoped order and its exact line. |
| `ix_stock_reservations_inventory` | `(store_id, product_id)` | Find reservations for one balance and join to pending orders for reconciliation. Also supports inventory FK checks. |
| `ix_inventory_movements_actor_user_id` | `(actor_user_id)` | Find movements referencing a user during FK checks. |
| `ix_inventory_movements_correlation_id` | `(correlation_id)` | Find movements for a request or correlated business action during incident review. |
| `ix_inventory_movements_balance_history` | `(store_id, product_id, occurred_at DESC, id DESC)` | Inventory history when `productId` is set. The leading pair also supports inventory FK checks. |
| `ix_inventory_movements_store_history` | `(store_id, occurred_at DESC, id DESC)` | Default store-wide history and time-range paging. |
| `ix_inventory_movements_order_item` | `(order_id, store_id, product_id)` where `order_id IS NOT NULL` | Find movements by `orderId` within the requested store and support order-item FK checks. The small per-order result can be sorted by time. |
| `ix_inventory_movements_event` | `(event_id, store_id)` where `event_id IS NOT NULL` | Resolve the movements grouped under an outbox event and support the event FK check. |
| `ux_inventory_movements_reserve`, `ux_inventory_movements_terminal` | `(order_id, product_id)` where the order ID is present and the kind is `reserve` or, for the terminal index, `confirm` or `release` | Enforce one reserve movement and one terminal movement per order item. |
| `ix_idempotency_records_store` | `(store_id)` | Find scoped keys referencing a store during FK checks. |
| `ix_outbox_events_store_id`, `ix_outbox_events_order_store` | `(store_id)`, `(order_id, store_id)`, respectively | Support the store and scoped-order FK checks. |
| `ix_outbox_events_dispatch` | `(dispatch_after_at, event_id)` where both `published_at` and `quarantined_at` are null | Claim due events in dispatch order, including expired leases. |
| `ux_outbox_events_order_created`, `ux_outbox_events_order_terminal` | `(order_id)` where the event type is `order.reserved` or legacy `order.created`, or, for the terminal index, one of `order.confirmed`, `order.cancelled`, `order.expired` | Enforce one reservation event and one terminal event per order, including orders with legacy creation events. |

The history scans evaluate movement kind and user enabled state within the existing cursor indexes. Payloads and response bodies are retrieved by their keys. Additional filter combinations, payload indexing, and receipt-retention scans need measured workload evidence. Keep the pending and dispatch predicates explicit in their queries, then validate plans on the [baseline dataset](non-functional-requirements.md#initial-workload-assumptions). [PostgreSQL partial indexes](https://www.postgresql.org/docs/current/indexes-partial.html)

## Transactions and invariant enforcement

- **Create order** - Resolve current authorization and claim the scoped key before locking inventory. Reserve in product ID order using the single-row update below. Use the database reservation instant for order creation and each `reserved_at`. Set the deadline from that instant and the configured lifetime. Write the order, lines, reservations, balance changes, outbox event, and movements in the claim transaction. The [idempotency protocol](#idempotency-protocol) governs retries and conflicts.
- **Confirm, cancel, or expire** - Lock the order and affected inventory rows, recheck state and evaluate the database clock after lock waits. For a legal transition, close the order, update stock, and insert the terminal event and movement history in one transaction. Reservations take their closure time and state from that order. Overdue pending orders still have active reservations until the expiry commit. A repeat or losing transition writes no new effects.
- **Adjust stock** — Authorize a store manager, materialize a zero balance safely if required, and lock the balance. Validate the adjustment against the current row. Insert one event and movement with the update in the same transaction. Compute deltas from the values used under that lock.
- **Publish and consume** - The Worker claims eligible rows in a short transaction, publishes outside that transaction, and records delivery under the current claim token. Consumers should record a successful result in the same transaction as any local effect before acknowledging. See the [delivery and retention policy](#delivery-and-retention-policy).
- **Audit access** - Record the actual outcome of each audited attempt. Commit successful membership, role, or account changes with the access audit in one transaction. Protected requests resolve current assignments.

The database checks row-local bounds, uniqueness, and references. The command workflows preserve cross-row rules: each committed order has at least one item, exactly one scoped key, and one reservation per item. Open reservations match pending orders, and each balance's `reserved` equals the sum of open reservation quantities for its store and product. Successful mutations also have the required linked event and movement history. An ordinary row `CHECK` cannot enforce these cross-row conditions. Restrict writes to approved command paths and verify the aggregate relationships with reconciliation tests. [PostgreSQL constraints](https://www.postgresql.org/docs/current/ddl-constraints.html)

### Single-row stock reservation

`PostgresInventoryReservation.TryReserveAsync` requires the caller's explicit transaction. One parameterized `UPDATE` matches the store and product and increments `reserved` only when `on_hand - reserved >= quantity`. The order workflow uses Read Committed, so a competing update waits for the row and PostgreSQL rechecks the predicate against the latest committed version. The update keeps on-hand stock unchanged and returns the new balance. An absent row or insufficient stock returns no balance and leaves inventory unchanged.

Use the returned balance for the reservation record. For movement history, on-hand stock is the same in both snapshots. Subtract the requested quantity from the returned reserved value to obtain the previous reserved value. The caller commits those records with the order in the same transaction, or rolls back the increment if order creation fails.

### Multi-item order creation

`POST /api/v1/orders` authorizes the actor and store before invoking `PostgresOrderCreation.CreateAsync`. The winning transaction locks the active store and catalog prices, then reserves each line in ascending product ID order. A missing balance or insufficient stock aborts the transaction and releases the key claim. After all rows are reserved, the service uses the database clock to set the reservation time and deadline. It commits the order, price snapshots, stock reservations, one movement per line, and the `order.reserved` event with the balance updates and the completed key claim. The API returns `201` after that commit.

The [reservation contention tests](order-reservation-contention.md) exercise 240 competing submissions per scenario, including mixed carts whose last line can fail after stock was reserved on earlier lines.

### Order transaction locks, timeouts, and retries

Creation claims its idempotency key, takes a shared store lock, and locks catalog products in PostgreSQL UUID order. It uses that same result order to acquire inventory locks with conditional updates. Confirmation, cancellation, and expiry lock an existing order first, then lock the selected store's inventory rows in the same PostgreSQL UUID order. Creation inserts a new order and never waits on an existing order row after acquiring inventory. Manual closure takes a shared store lock before touching inventory, and expiry skips order locks held by another transaction. Inventory adjustments write one balance at a time. This removes the cycle where reversed carts each hold a balance needed by the other. Other database activity can still cause a transaction to abort.

Every order write attempt sets a transaction-local `lock_timeout` of 3 seconds and `statement_timeout` of 10 seconds. The former caps each lock wait and the latter caps each SQL statement. Both are below the default client command timeout and apply from the idempotency claim or order lock through commit. The settings revert when the transaction ends. [PostgreSQL timeout settings](https://www.postgresql.org/docs/current/runtime-config-client.html)

| Database outcome | Order write behavior |
| --- | --- |
| `40P01` deadlock, `40001` serialization failure | Retry the complete transaction on a fresh context, at most twice after the first attempt, with a retry delay capped at 250 ms. Exhaustion returns `503 service-unavailable` for the API. |
| `55P03` lock unavailable, `57014` PostgreSQL query canceled | Roll back and return `503 service-unavailable` for an active API request. The command makes one attempt. The Worker can revisit an eligible order on a later poll. |
| Validation, insufficient stock, conflicting state, or other constraint failures | Preserve their normal outcomes and perform no automatic transaction retry. |
| Transport error or unknown commit acknowledgment | Surface the failure without replaying the transaction in-process. For creation, resend the same key and canonical cart to recover a committed result. For confirmation or cancellation, repeat the same action to recover a committed closure. |

The narrowly scoped strategy applies to order writes. A create retry rechecks store eligibility, catalog prices, and stock. The same create-key claim remains atomic with the order, movements, and outbox event. A closure retry rechecks the locked order, balances, and deadline, and writes only one terminal event. These transactions contain database writes only. [PostgreSQL serialization failure handling](https://www.postgresql.org/docs/current/mvcc-serialization-failure-handling.html), [EF Core commit failures and idempotency](https://learn.microsoft.com/en-us/ef/core/miscellaneous/connection-resiliency#transaction-commit-failure-and-the-idempotency-issue)

The PostgreSQL fault tests inject server SQLSTATEs from a deferred trigger after writes have been staged. They also hold a real inventory lock through the timeout and simulate a lost acknowledgment after a successful commit. [Retry and timeout tests](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.OrderTransactionRetry.cs)

```powershell
dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj -c Release --filter 'FullyQualifiedName~OrderCreationRetriesOnlySelectedAbortedTransactions|FullyQualifiedName~OrderConfirmationRetriesADeadlock|FullyQualifiedName~OrderLockTimeoutRollsBack|FullyQualifiedName~OrderCreationRecoversAnUncertainCommit|FullyQualifiedName~OrderReservationContentionTests'
```

### Shared products across stores

Inventory uses the composite key `(store_id, product_id)`. Reservation updates and confirmation locks filter on the order's store as well as its product IDs. Reservation and movement links also carry the store ID, so a shared catalog product resolves to a different inventory balance at each store.

The PostgreSQL regression test locks North's balance while North submits a three-unit order and proves South can reserve five units for the same product before North's lock is released. It reverses the lock direction for confirmation and checks both balances between commits, then verifies that orders, reservations, movements, and outbox events stayed in the owning store. A separate API case verifies that another store's available units cannot satisfy a shortage. Associates receive `403` for create requests outside their assigned store and `404` for confirmation requests targeting a hidden order. [Store isolation tests](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.OrderStoreIsolation.cs)

Both tests passed in three consecutive runs against PostgreSQL 19.0. The concurrency case finished with North at four on hand and South at eight on hand, both with zero reserved. Unauthorized attempts left both legitimate orders reserved and added no idempotency, movement, or outbox records.

```powershell
dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj -c Release --filter 'FullyQualifiedName~ConcurrentStoreOrdersForSameProduct|FullyQualifiedName~SharedSkuOrderCommands'
```

### Confirmation and cancellation competing with expiry

Each path starts a PostgreSQL `READ COMMITTED` transaction and acquires `FOR NO KEY UPDATE` on the same order row. Confirmation and cancellation wait for this lock. The expiry Worker scans for candidates and uses `SKIP LOCKED` when it tries to claim each one. A scan can see a still-reserved order while a manual closure is uncommitted. The claim skips that locked row. A stale candidate claimed after a manual closure reads the committed terminal status and stops before touching stock.

After checking the locked order status, the command locks the affected inventory rows by product ID and samples PostgreSQL `clock_timestamp()` as a UTC instant. The timestamp taken after lock waits determines eligibility. Confirmation and cancellation require `decision_time < expires_at` and can commit after the deadline if they decided before it. Expiry is eligible at `decision_time >= expires_at`. A manual command that waits across the deadline while the order remains reserved returns `409 order-expiry-reached`. If expiry already committed, the manual command reads `expired` and returns `409 order-state-conflict`.

One commit closes the order and its reservations, subtracts the reserved quantity for each line, and inserts the corresponding inventory movements and terminal event. Confirmation also subtracts on-hand quantities. Cancellation and expiry keep on-hand stock unchanged. The partial unique index `ux_outbox_events_order_terminal` enforces one terminal event per order across all three actions. Retrying an already completed transition has no stock or outbox effects.

The PostgreSQL regression cases use a controlled clock with the real API, hosted Worker, and database transactions. The API test sends confirmation one microsecond before, exactly at, and one microsecond after the deadline. The race tests cover a pre-deadline decision that commits after the Worker skips its claim, a waiting manual command that sees a committed expiry, and confirmation reaching the deadline while it waits for inventory. The race tests check that the winning transaction applies stock once and preserves another order's reservations. [API tests](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.OrderConfirmation.cs), [race tests](../tests/RetailFlow.IntegrationTests/OrderExpiryTests.ManualClosureRace.cs)

On disposable PostgreSQL 19.0, all eight boundary and race cases passed in three consecutive runs. The five race cases each verified one committed terminal state and the matching inventory movements and outbox event.

```powershell
dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj -c Release --filter 'FullyQualifiedName~OrderConfirmationUsesTheExactDatabaseDeadline|FullyQualifiedName~ManualClosureAndExpiryRace'
```

### Rollback at intermediate order writes

Nine integration cases exercise creation, confirmation, and cancellation at three stages each. A test fixture installs a PostgreSQL `AFTER` trigger in its disposable database. The trigger fails once after the first inventory balance changes, after PostgreSQL writes the order or its new status, or after the first movement is inserted with its outbox event. A sequence records that the selected checkpoint was reached even though the transaction rolled back.

The cases compare the complete committed snapshot before and after the failure, including inventory quantities and timestamps, orders and items, reservations, movements, outbox events, and idempotency bindings. Confirmation and cancellation also preserve a separate active order on the same stock. Each test then resubmits the same command and verifies one commit and a replay with no extra writes. The fault objects are installed by the integration test assembly and removed with its test database. [Intermediate rollback tests](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.OrderIntermediateRollback.cs)

All nine checkpoint cases passed in two consecutive runs on disposable PostgreSQL 19.0. Each of the 18 failures reached its selected checkpoint, and each resulting committed snapshot matched the baseline.

```powershell
dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj -c Release --filter 'FullyQualifiedName~IntermediateOrderWriteFailureRestoresAllCommittedState'
```

### Idempotency protocol

1. Resolve the authenticated user from the server-side identity, authorize store access, and validate the request on every attempt. Scope order creation keys to the actor and `orders.create`, and preserve the key's exact spelling. The canonical payload is the stored store ID plus the hash of the versioned product and quantity list sorted by product ID. Current catalog prices are server data and are excluded from the hash.
2. `IdempotencyExecutor` claims the key before executing the operation. It uses a unique `INSERT … ON CONFLICT DO NOTHING` in a Read Committed transaction. A simultaneous claimant waits for the winner to commit or roll back. The callback stages only transactional database work on the supplied context, including outbox events for external effects.
3. The winner stores the response and commits the claim with its database changes. Rollback removes both the claim and its effects, so a waiter can claim the key and execute. Cancellation and timeouts during the wait follow the operation's normal retry rules. A retry after an uncertain commit uses the same key and hash to recover the outcome.
4. When the insert loses, a separate statement reads the committed record. Matching store and hash replay the result without calling the callback. Order create replays load the referenced order with current authorization and return `200`. Other opted-in operations can return the original status and serialized JSON text. A different store or hash produces `409 idempotency-conflict` at the order API boundary.

Keep successful order-create keys with their orders. If an upgrade finds the same key already committed at multiple stores for one caller, the first completed binding owns the key and each historical order remains replayable at its original store with its original payload. Retain records for other operations until their supported retry window is defined. Bindings store the store ID, the request hash, and a replay-safe result. Client request bodies, credentials, and error details stay outside the record.

The order idempotency integration test blocks the first HTTP request after its claim, then uses `pg_stat_activity` to confirm that nine more requests are blocked on their inserts before releasing the first. It checks commit, conflicting payloads, and failures both during reservation and after all order writes have been staged. In every case, the requests produce one committed key, one order, one set of reservations and inventory movements, and one outbox event.

## Ownership and deletion policies

| Data | Write owner | Lifecycle and deletion policy |
| --- | --- | --- |
| `stores`, `products` | Stores and Catalog provisioning | Retain stable IDs, store codes, and SKUs. Controlled provisioning can update details, active status, and product prices. Physical deletion and retirement workflows are outside v1.0. |
| `users`, `store_memberships`, `access_audit` | Access | Disable accounts and revoke memberships without deleting them. Retain rows referenced by orders and audit history. Keep successful access changes append-only. |
| `inventory`, `inventory_movements` | Inventory commands shared with order actions | Maintain balances in place. Keep zero balances once created to preserve references. Movement history is append-only. No operational deletes or arbitrary balance edits. |
| `orders`, `order_items`, `stock_reservations`, `idempotency_records` | Orders commands and Worker expiry | Order creation fixes store, lines, quantities, and deadline. Close an order and its reservations once. Retain terminal history. Keep the original create key for the lifetime of the order. |
| `outbox_events`, `processed_messages` | Business commands insert outbox events. Worker controls delivery metadata and consumer receipts. | Retain both in v1.0. Monitor storage growth. A future archive must preserve audit links and deduplication for every event that can still be redelivered or replayed. Never purge unpublished events. |

Use separate migration and runtime database roles. Deny runtime schema changes and arbitrary deletion. Give append-only audit/movement/receipt tables insert and scoped read permissions without update/delete. Use role-specific table or column permissions for the mutable rows each host needs. The Worker expiry path can update inventory and orders, and the consumer handler has no inventory write path.

PostgreSQL also blocks row edits, deletes, and truncation of access audit history. Order-bound idempotency records and unpublished outbox rows reject direct deletes. Both tables block truncation. Published events linked from inventory movements are retained by the movement foreign key. The schema-hardening downgrade refuses to remove movement columns once they contain audit links.

## Delivery and retention policy

- The audit consumer uses a stable name, `retailflow.audit`, with the envelope's `eventId`. PostgreSQL claims the pair with `INSERT ... ON CONFLICT DO NOTHING` inside a read-committed transaction. A competing delivery waits for the first transaction to finish. The receipt and any additional PostgreSQL effects written through the supplied context commit together. The audit handler records its result in the receipt itself.
- A matching committed receipt makes redelivery safe to acknowledge. A receipt with the same key and a different type or schema version causes rejection. If a handler fails before commit, the receipt and its database writes roll back. If a commit succeeded but the acknowledgement was lost, a retry finds the existing receipt. Consumer callbacks must keep their effects in the transaction.

- A new outbox row starts with zero attempts and a dispatch time at or after creation. Each Worker claims a bounded batch using `FOR UPDATE SKIP LOCKED`, assigns a fresh token and a 60-second lease, and increments attempts in the same statement. PostgreSQL's default `READ COMMITTED` isolation is sufficient because the statement locks and updates the same rows before committing. Other workers skip locked and actively leased rows. The Worker renews each current lease before publishing under the 20-second batch budget. Broker I/O runs outside the claim transaction.
- Renewing, marking success or failure, and releasing untouched rows all require the current claim token and an unexpired lease. PostgreSQL checks the lease with `clock_timestamp()` after locking the row. An expired owner loses write access even before a replacement claims its row. Shutdown or a crash leaves unsettled rows recoverable when the lease expires.
- After a transient failure, the Worker clears the claim and schedules exponential backoff from one second up to 60 seconds. When a transport error ends a batch, untouched rows are released without spending an attempt. A missing or invalid correlation ID or an exhausted retry budget moves the row to quarantine with a stable error code. An approved recovery can release a validated quarantined event to normal dispatch. [Worker settings](local-configuration.md) · [Administrative event recovery](event-recovery.md)
- Mark `published_at` and clear the claim after confirmed routing while the lease is active. RabbitMQ may already hold the message when the Worker crashes or loses ownership, so a later attempt can deliver the same event ID and payload again. Consumers must deduplicate on `(consumer_name, event_id)` and commit the receipt and local effect together before acknowledging. An expired final attempt can go to quarantine with its broker outcome still unknown.
- Retain outbox rows and receipts throughout v1.0 and monitor their growth. Any future archive must preserve audit links and keep receipts through the longest supported broker redelivery or replay window. Unpublished events, including quarantined rows, require operator resolution before any cleanup plan.

## Order analytics projection

Apply the `AddOrderAnalyticsProjection` migration before starting the new Worker. The Worker consumes the four order transition types from `retailflow.analytics.orders`. It uses that same consumer name in `processed_messages` and commits the receipt and projection update in one transaction before acknowledging the delivery. The `order_analytics` table holds one row per order with its store, creation time, latest projected state and transition time, last applied event ID, and completed USD sales amount.

| Incoming event | Projected state | Completed sales |
| --- | --- | --- |
| `order.reserved` | Reserved if the order has no projection | Zero |
| `order.confirmed` | Confirmed | Immutable order total |
| `order.cancelled` | Cancelled | Zero |
| `order.expired` | Expired | Zero |

Delivery can repeat or arrive out of order. A terminal event can create the projection before its reservation arrives. The PostgreSQL upsert lets a terminal state replace a reservation and prevents a later reservation from overwriting a terminal state. The order domain allows one terminal transition. Before applying a new delivery, the consumer verifies the event against its persisted outbox row and checks that a terminal event agrees with the committed order. Version 1 events omit prices, so confirmed sales use the order's immutable total.

The projection reflects delivered events and can lag the write database. The existing order-summary endpoint counts committed orders by creation time. Completed sales from the projection use confirmation time, stored in `state_changed_at` for confirmed rows. The authoritative sales calculation and its reservation metrics are defined in the [sales analytics data model](sales-analytics.md). For a completed-sales query against the projection, use a half-open UTC range:

```sql
SELECT store_id, count(*) AS completed_orders, sum(completed_sales_amount) AS completed_sales_usd
FROM retailflow.order_analytics
WHERE status = 'confirmed'
  AND store_id = '11111111-1111-1111-1111-111111111111'
  AND state_changed_at >= '2026-12-01T00:00:00Z'
  AND state_changed_at <  '2026-12-02T00:00:00Z'
GROUP BY store_id;
```

The store and creation-time index supports lifecycle summaries. The partial store and transition-time index covers confirmation-window sales. Use `rebuild-analytics` to reconstruct the projection or backfill historical orders from PostgreSQL. The rebuild uses retained outbox rows only for optional event provenance and preserves consumer receipts. `last_event_id` can be null when the corresponding envelope is unavailable. Replay a retained envelope with its original identifiers to recover an individual delivery. [Analytics rebuild runbook](analytics-rebuild.md), [administrative event recovery](event-recovery.md)

## Verification for the migration task

- Use real PostgreSQL integration tests to reject negative balances, cross-store line references, duplicate SKUs, mismatched idempotency ownership, duplicate terminal movements, invalid lifecycle timestamps, and deletes of referenced rows. Verify a valid zero balance and all allowed movement shapes.
- Run multi-SKU rollback, last-unit contention, concurrent key replay, adjustment/reservation races, and exact-deadline expiry. Reconcile each balance against active reservations and verify that terminal actions close all reservations and write exactly one logical event.
- Verify rollback produces no partial movements or outbox records. Restart a Worker after claiming but before marking an event published, and redeliver a processed message. Confirm the stable event ID produces one durable consumer result.
