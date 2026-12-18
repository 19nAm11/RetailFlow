# RetailFlow v1.0 business rules

These rules apply to the workflows in [requirements.md](requirements.md) and [user-stories.md](user-stories.md). Inventory, reservations, order status, and audit records are authoritative in PostgreSQL. The order domain defines immutable USD price snapshots and uses the decision time supplied by the caller.

## Store lifecycle

An MFA-authorized Admin can disable or reactivate a store. Deactivation updates the store row and preserves its memberships, inventory, order history, and recorded deadlines.

| Workflow | While the store is disabled |
| --- | --- |
| New orders | New order creation is denied. |
| New stock adjustments | Receipts and corrections are denied. |
| Existing reserved orders and reservations | Units stay reserved until expiry commits. Manual confirmation and cancellation are paused. The Worker can still commit expiry and release stock. |
| Historical reads and reports | MFA-authorized Admins can read them. Staff and Viewer access based on store membership is suspended. |
| Reactivation | Enabled users recover their unrevoked memberships. Reserved orders before their original deadline can resume normal processing. |

PostgreSQL serializes new orders, manual closure, and receipt or correction records with an active-store check under a store-row lock. An operation that gets its active-store lock first can commit before deactivation. An operation that checks after deactivation commits is rejected and its transaction rolls back. Expiry remains available during deactivation. [PATCH contract](api-contract.md#session-context-stores-and-inventory)

## Product lifecycle

An MFA-authorized Admin can update a product's name, description, USD unit price, or active status. Deactivation retains the product, inventory, and order references.

| Workflow | Effect of product deactivation |
| --- | --- |
| New orders and reservations | Reject the entire new order if any product is inactive. PostgreSQL checks product activity under a row lock for new order lines, reservation links, and reserve movements. The write holding the product lock first determines the outcome. |
| Existing reservations | Keep their original units and deadline. Confirmation, cancellation, and expiry follow the ordinary order and store rules. |
| Historical prices | Keep the recorded line prices and order totals. Later catalog price changes apply to future orders. |
| Reactivation | Allows new reservations using the current catalog price and normal stock rules. |

[Product PATCH contract](api-contract.md#product-administration)

## Inventory quantities and availability

Each inventory balance belongs to one store and one SKU. Units are whole numbers. Orders use strictly positive quantities. A provisioned SKU with no stock balance has zero on-hand, reserved, and available units at that store. Stock at another store cannot fulfill an order at the selected store.

| Quantity | Definition | Committed-state rule |
| --- | --- | --- |
| `on_hand` | Units recorded at the store, including units held for reserved orders. | `on_hand >= 0` |
| `reserved` | Units held by committed `Reserved` orders for this store and SKU, including overdue orders awaiting release. | `0 <= reserved <= on_hand` |
| `available` | Unreserved units in stock. Reserving them requires an active product and store. | `available = on_hand - reserved`. It is derived from the committed balance and cannot be edited independently. |

For example, 10 on-hand and 3 reserved means 7 available. With exactly 7 available, a reservation for 7 can succeed and leave zero available. A reservation for 8 must fail. The server makes this decision from the current database balance, including when the UI showed a different value before submission.

Each recorded store/product balance has a nonnegative reorder threshold. The balance is low on stock when `available <= reorder_threshold`. A zero threshold matches zero available units. A reservation can make a balance low on stock as soon as the reservation commits, while its on-hand quantity stays the same.

The replenishment summary selects balances strictly below the availability threshold. It divides the availability gap into units missing from on-hand stock and units made unavailable by reservations. It suggests the number of units needed to bring on-hand stock up to the threshold. [Replenishment formula](api-contract.md#replenishment-summary)

## Allowed stock movements

Each successful adjustment applies to one SKU at one store. A manager assigned to that store supplies the quantity change and a receipt reason or correction reason code. The system derives the new balance from the current committed balance. Quantities outside the supported numeric range, fractions, and zero-value adjustments are rejected. Reserving and releasing stock are effects of order actions.

| Movement | Input | Change to `on_hand` | Change to `reserved` | Condition |
| --- | --- | ---: | ---: | --- |
| Stock receipt | Positive whole units `q` | `+q` | `0` | Result fits the supported balance range. |
| Upward correction | Positive whole units `q` | `+q` | `0` | Result fits the supported balance range. |
| Downward correction | Positive magnitude `q`, entered as `-q` | `-q` | `0` | Resulting on-hand is at least the current reserved quantity. Equality is valid. |

Stock transfers, manual edits to reserved balances, backorders, returns, and partial fulfillment are outside v1.0. A correction records an observed stock change. It does not cancel orders or move their commitments to another store.

Product creation writes only catalog data. Inventory initializes per store and product when the first receipt or positive correction commits. Until then, a stock lookup returns zero quantities and a null `updatedAt`. Declined adjustments leave no new balance or history. A disabled store rejects adjustments. A disabled product can still have its physical stock counted or received at an active store, while the product lifecycle rules govern reservations.

The caller authorizes access before invoking the use case. PostgreSQL locks the store before the product reference and the store/product balance. The domain validates the adjustment against that locked balance. A successful write commits the balance, one movement with before and after values, and one linked `inventory.adjusted` outbox event in the same transaction. An internal retry checks for the original movement before applying the delta again.

## Order states and effects on stock

An order belongs to one store and has at least one line. Each SKU appears at most once. Store, lines, quantities, and expiry timestamp are fixed once the order is created. Authorized Store Staff create, confirm, and cancel orders for assigned stores. The Worker expires overdue orders. Given a committed line quantity `q`, apply the following effects to that order's store and SKU for every line.

| Action | Before → after | `Δ on_hand` | `Δ reserved` | `Δ available` | Condition or result |
| --- | --- | ---: | ---: | ---: | --- |
| Create and reserve | No order → `Reserved` | `0` | `+q` | `-q` | Every product is active, every line has at least `q` available, and the request passes validation. |
| Confirm fulfillment | `Reserved` → `Confirmed` | `-q` | `-q` | `0` | A user decides before the expiry timestamp. |
| Cancel | `Reserved` → `Cancelled` | `0` | `-q` | `+q` | A user decides before the expiry timestamp. |
| Expire | `Reserved` → `Expired` | `0` | `-q` | `+q` | The Worker decides at or after the expiry timestamp. |
| Replay an equivalent create | Existing order → same state | `0` | `0` | `0` | Return that order's ID. An order that has since reached a terminal state stays terminal. |
| Repeat the successful terminal action | Same terminal state → same state | `0` | `0` | `0` | Return the recorded result. Repeated Worker expiry is a no-op. |
| Request a conflicting terminal action | Existing state → same state | `0` | `0` | `0` | A manual action that conflicts with the recorded terminal outcome or crosses the expiry boundary returns HTTP `409`. A Worker finding a terminal order skips it. |
| Read, validate a cart, or reject or roll back a write | Existing state → same state | `0` | `0` | `0` | A read or validation provides no reservation. A rejected or rolled-back attempt produces no committed movement. |

`Confirmed`, `Cancelled`, and `Expired` are terminal. A different action on a terminal order throws. Repeating the same action returns `false` and preserves the original closure. A new reservation after cancellation or expiry requires a new order.

`CreatedAtUtc` is the creation and reservation instant, and `ExpiresAtUtc` is the fixed deadline. Every decision must use UTC and occur at or after creation. The first valid terminal action records `ClosedAtUtc` and `ClosedByUserId`. Confirmation and cancellation require a user ID. Expiry leaves `ClosedByUserId` null, with the Worker recorded on the inventory movement. `UpdatedAtUtc` equals the close time once set and the creation time while reserved.

Creation applies a `Reserve` movement to each order line. The terminal domain methods expose the matching movement kind on a successful transition. Confirmation produces `Confirm`, and cancellation or expiry produces `Release`. A replay yields no movement kind. The caller applies the movement to each line's reserved quantity and commits the order, balances, and audit records together.

Each reservation belongs to one order line and the matching store inventory. It uses the line's fixed quantity and the order's original expiry time. Its state follows the order directly.

| Order status | Reservation state |
| --- | --- |
| `Reserved` | `Active`, including overdue orders awaiting the Worker |
| `Confirmed` | `Consumed` |
| `Cancelled` or `Expired` | `Released` |

An order closes its reservations at the same instant. Only the first successful order transition authorizes the matching stock change. A retry of the same transition preserves the original closure.

## Expiration and concurrent actions

- Set `expires_at` in UTC when the order is reserved, using the configured reservation lifetime of 15 minutes by default. A configuration change applies only to new orders. Reads, retries, and repeated actions never extend an existing reservation.
- Evaluate the current status and time together when deciding the transition under database concurrency protection. Use authoritative database time at the decision point, including after any wait for a competing operation. Confirmation and cancellation are eligible only while `decision_time < expires_at`. Expiry is eligible at `decision_time >= expires_at`.
- A reserved order can be overdue before the Worker commits its expiry. Its units remain reserved and unavailable during that interval. The UI can indicate that the deadline has passed. The committed transition makes the order `Expired` and releases the stock.
- If confirmation and cancellation compete, only one can commit. If a manual action competes with expiry, status and the deadline are checked before applying effects. The Worker retries overdue orders after interruptions. With healthy dependencies and a running Worker, the released stock is visible within 60 seconds of the deadline.

## Idempotency and multi-item atomicity

- Every create requires an idempotency key scoped to the authenticated actor and `orders.create` operation. The same key, store, and equivalent product-to-quantity mapping identify one order. Sort validated products before computing the request hash, and reject duplicate products.
- Within that scope, an equivalent replay returns the original order ID. A different store, product, or quantity under a successfully bound key returns HTTP `409`. The binding lasts while the order is retained. Authorization is checked on each attempt, including replays. Another actor has a separate key scope.
- Commit the successful key binding, order, every reservation, related audit records, and one logical creation outbox event in a single PostgreSQL transaction. Concurrent requests with the same scoped key cannot create more than one order. If an attempt rolls back before the key is bound, it leaves no reservation or order behind and the request can be retried.
- Check all lines against the current balances under concurrency protection. If a line cannot be reserved or the write fails, roll back all lines. Confirmation, cancellation, and expiry also apply to every line atomically with the order state, its audit records, and one logical outbox event. Concurrent orders and stock corrections cannot overcommit a SKU.
- A lost response after commit is recovered by replaying the same create key or repeating the same terminal action. Both return the recorded result without new stock, audit, or event effects. Redelivery of an event uses its stable event ID to deduplicate consumer processing durably.

## Price snapshots and monetary precision

Each v1.0 order line snapshots a USD unit price. The order total is the sum of the line totals. Promotions, tax, payments, and refunds are outside v1.0.

- Read all requested product prices from PostgreSQL in the order creation transaction. Lock the store first, then take shared locks on product rows in product ID order before locking inventory. Product price and activation changes wait until the order commits or rolls back. Only active products with a valid USD price can be ordered. An explicit zero price is valid.
- Build each line from its stored price and integer quantity. Save the snapshots and the order's USD total with the reservations in the same transaction. Unknown or inactive products reject the whole cart.
- A committed snapshot is immutable across catalog price changes and terminal actions. A replay of the original create returns the original order and snapshots even if the current catalog price changed. Cancelling or expiring a priced order releases stock and preserves the snapshot for history.
- Use USD amounts with two fractional digits. Represent amounts exactly using C# `decimal` and PostgreSQL `numeric` with a whole-cent constraint, or exact integer minor units throughout. Use a fixed-decimal or integer-minor-unit representation at API and UI boundaries. Binary floating point is unsuitable for money arithmetic.
- Accept unit prices from USD 0.00 through 9,999,999,999.99 in whole cents. Reject fractional cents, including half-cent values. Extra trailing zeroes have the same monetary value. Multiply each snapshot by its quantity and sum the lines with exact decimal arithmetic. Line totals and order totals may be at most USD 9,999,999,999,999,999.99.

## Audit requirements

- Record every successful adjustment, order creation, confirmation, cancellation, and expiry. Record a stable audit identifier, UTC occurrence time, actor ID or Worker identity, action, affected store and SKU, order ID when applicable, and the before/after balances or equivalent reconstructable deltas. For order actions, include the resulting status and previous status where applicable. For adjustments, include the manager's reason.
- Preserve historical records as append-only business history. Managers and Admins can review inventory history within their authorized scope. Record the actor and outcome of access changes separately from stock movement history.
- Persist business state, inventory effects, audit history, and one logical outbox event per successful business action together. A rejected command, rollback, idempotent replay, or duplicate delivery adds no stock movement history. Operational logs may record failed attempts and retries without misrepresenting them as committed movements.
- Correlate the business action and durable audit with the outbox event and consumer outcome. RabbitMQ delivery can repeat. The consumer commits the processing result and deduplication receipt together before acknowledging the message. Credentials and tokens must never appear in history, logs, or telemetry.

## Edge cases and impossible states

| Situation | Required outcome |
| --- | --- |
| Catalog SKU exists at two stores, but only one has stock. | Only the stocked store can reserve the units. |
| A later cart line is short, invalid, or fails during persistence. | No committed order, reservation, audit record, or creation event from that attempt. |
| Two carts request the last available unit. | At most one succeeds. Negative availability is impossible in committed state. |
| A manager's correction would reduce on-hand below reserved. | Reject it. Equality is permitted and leaves zero available. |
| A manual action reaches its decision at the exact expiry timestamp. | Confirmation and cancellation return `409`. The Worker is eligible to expire the order. |
| An order remains `Reserved` past its deadline during Worker downtime. | This is a valid temporary state. Its stock remains reserved until expiry commits. |
| An order is terminal but still contributes to reserved, or a `Reserved` order has only some lines reserved. | Both are impossible committed states. Treat any occurrence as a data-integrity incident. |
| `on_hand < 0`, `reserved < 0`, `reserved > on_hand`, or `available` differs from the derived value. | All are impossible committed balances. Enforce the quantity bounds in PostgreSQL and derive availability from the balance. |
| A terminal order is reopened, stock changes twice for one terminal action, or two orders share a successful scoped create key. | All are impossible committed states. Rejected conflicts and replays preserve the original outcome. |
| A committed movement has no audit history or corresponding outbox event. | This is an impossible committed outcome for the business action. A broker outage can delay delivery while the outbox event remains persisted. |
