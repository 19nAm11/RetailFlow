# RetailFlow v1.0 user stories

These stories build on the [v1.0 requirements](requirements.md). Stories marked **Must-have** support the release scope. Stories marked **Optional** have acceptance criteria for a future implementation.

## Roles and access

| Role | Store scope | Permissions |
| --- | --- | --- |
| Admin | All stores | Operations administrator. Provisions accounts, assigns access, manages controlled product and store data, and reads inventory, orders, and inventory history. |
| Store Staff | Assigned stores | Associates read stock and orders and create, confirm, and cancel orders. Managers have the same access and can also adjust stock and review inventory history. |
| Viewer | Assigned stores | Read-only access to the store catalog, inventory, and order details. Analytics access is optional. |
| Worker | All stores, for expiry | System actor that expires overdue orders. |

Viewer is a proposed role for the v1.0 access model. Admin does not implicitly receive Store Staff write permissions. The product and store stories use controlled provisioning. Dedicated product and store editing screens are optional extensions.

## US-01 · Sign in and access authorized stores

**Must-have · Admin, Store Staff, Viewer · FR-01, AC-01**

As an authorized user, I want to sign in and open a store in my scope so I can work with its data using my assigned permissions.

- **Preconditions** — The account has been provisioned and has a role. Store Staff and Viewer accounts need an active store assignment to access store data.
- **Normal flow** — The user signs in, sees the stores in their scope, and opens one. RetailFlow shows the actions available to their role and checks both role and store on each protected API request.
- **Alternative flows** — An Admin can switch between any provisioned stores. A Store Staff or Viewer account with no active assignments sees an empty store list. A user whose access was revoked can select another store they still have access to.
- **Failure cases** — Invalid credentials fail sign-in. The API returns `401` for an unauthenticated request and `403` for an authenticated request to a known store outside the user's scope or an operation outside their role.
- **Acceptance criteria**
  - **Given** a Viewer assigned only to Store A, **when** they sign in, **then** Store A appears in the selector and its inventory can be opened.
  - **Given** the same Viewer is authenticated, **when** they request Store B data directly or send a stock adjustment to Store A, **then** the API returns `403` and discloses or changes no protected data.
  - **Given** an active session for Store Staff whose assignment to Store A is revoked, **when** they make their next protected request to Store A, **then** the API returns `403`.
  - **Given** no authenticated session, **when** the client requests protected order data, **then** the API returns `401` with no order data.

## US-02 · Provision a user and manage store access

**Must-have · Admin · FR-01, NFR-03, AC-01**

As an Admin, I want to provision accounts and assign or revoke store access so each person can do the work their role permits.

- **Preconditions** — The Admin is authenticated. The intended role and any requested stores are known.
- **Normal flow** — The Admin provisions the account, selects its role and store assignments, then saves. RetailFlow records the actor and outcome and applies the saved access on the account's next protected request.
- **Alternative flows** — The Admin adds a store to an existing account, revokes a single assignment, or provisions an account before assigning stores. Revoking one store preserves the user's other assignments.
- **Failure cases** — Invalid roles or unknown stores are rejected without partially saving a request. Store Staff and Viewers cannot grant or revoke access. A failed save preserves the account's previous effective permissions.
- **Acceptance criteria**
  - **Given** a valid Viewer account request with only Store A assigned, **when** the Admin saves it, **then** the Viewer can read Store A, has no Store B access, and the access record identifies the Admin and outcome.
  - **Given** a manager of Stores A and B, **when** the Admin revokes Store A, **then** the next Store A request is denied and Store B permissions still apply.
  - **Given** a request containing a valid store and an unknown store, **when** the Admin submits it, **then** validation fails and no assignment from that request is applied.

## US-03 · Maintain the product catalog

**Must-have · Admin · v1.0 controlled provisioning, FR-02, FR-04**

As an Admin, I want to provision products with stable SKUs so Store Staff can select the right item and refer to it consistently in inventory and orders.

- **Preconditions** — An authorized operator has the approved catalog data. Each new product has a unique SKU and a display name.
- **Normal flow** — The Admin submits the approved entry through the controlled provisioning workflow. RetailFlow validates the SKU and name, adds the product, and makes it available to catalog lookups. Stock is established separately through inventory adjustments.
- **Alternative flows** — The Admin corrects a display name through provisioning while keeping the SKU stable. A newly provisioned SKU without stock cannot satisfy a reservation until stock has been received.
- **Failure cases** — Reject blank required fields and a create request that duplicates an existing SKU. A failed validation or save leaves the existing product and stock intact.
- **Acceptance criteria**
  - **Given** SKU `RF-101` does not exist, **when** the Admin provisions it with a valid name, **then** it is discoverable by SKU and provisioning creates no available units.
  - **Given** orders already reference `RF-101`, **when** the Admin corrects its display name, **then** those orders still resolve to the same SKU and their quantities and statuses are preserved.
  - **Given** `RF-101` already exists, **when** the Admin submits another create with that SKU, **then** the duplicate is rejected and the original product remains intact.

## US-04 · Maintain the store directory

**Must-have · Admin · v1.0 controlled provisioning, FR-01, FR-02**

As an Admin, I want to provision stores with stable identifiers so inventory, orders, and access can be tracked separately at each location.

- **Preconditions** — The Admin has approved store data with a unique store identifier and a display name.
- **Normal flow** — The Admin submits the store through controlled provisioning. RetailFlow validates the entry, creates the store, and makes it selectable to the Admin. The Admin can grant staff or Viewer access through US-02.
- **Alternative flows** — The Admin corrects the display name through provisioning. Existing store identifiers, inventory, orders, and access assignments remain associated with the same store.
- **Failure cases** — Reject a duplicate store identifier or a missing required name. Failed provisioning leaves the store directory and effective user assignments unchanged.
- **Acceptance criteria**
  - **Given** a new valid Store B entry and a Viewer assigned only to Store A, **when** Store B is provisioned, **then** the Admin can select Store B and the Viewer still sees only Store A.
  - **Given** an existing store with inventory and orders, **when** the Admin corrects its name, **then** the new name is displayed and both records remain accessible under the same identifier.
  - **Given** a store identifier already exists, **when** the Admin submits a second create with that identifier, **then** the request is rejected and the original store and its assignments are preserved.

## US-05 · Look up stock and review orders

**Must-have · Store Staff, Viewer, Admin · FR-01, FR-02, FR-10**

As a Viewer or Store Staff member, I want to look up inventory and review orders for my assigned store so I can answer questions about availability and order status.

- **Preconditions** — The user is authenticated. The selected store is within the user's scope and the product catalog is provisioned.
- **Normal flow** — The user selects a store, looks up a SKU, and sees on-hand, reserved, and available units from the current committed balance. The user opens the order list, filters by status, and selects an order to view its status, lines, and reservation expiry where applicable.
- **Alternative flows** — A search with no matches shows an empty result. Switching stores updates both inventory and orders. Managers and Admins can also review adjustment and reservation history for their authorized stores.
- **Failure cases** — Access to an out-of-scope store or order is rejected. A failed data read shows that data could not be loaded and allows a retry. A failed read must never be shown as zero stock or a successful empty search.
- **Acceptance criteria**
  - **Given** Store A holds 10 units of a SKU with 3 reserved, **when** its Viewer looks up the SKU, **then** the result shows 10 on-hand, 3 reserved, and 7 available.
  - **Given** Store A has one `Reserved` and one `Expired` order, **when** Store Staff filter for `Expired`, **then** only the expired order appears and its details show its lines and recorded status.
  - **Given** a manager can access Store A and a Viewer has the same store scope, **when** each requests its inventory history, **then** the manager receives the audit entries and the Viewer receives `403`.

## US-06 · Receive stock or correct a balance

**Must-have · Store Staff with manager permissions · FR-02, FR-03, FR-08, AC-02**

As a store manager, I want to record receipts and corrections with a reason so stock balances match the physical count and staff can trace the changes.

- **Preconditions** — The manager is authenticated and assigned to the target store. The SKU is provisioned. The manager knows the quantity change and reason.
- **Normal flow** — The manager selects the store and SKU, supplies a signed whole-unit change and a reason, and submits. RetailFlow validates the change against the current committed balance and commits the new on-hand quantity, audit entry, and one outbox event together. The manager sees the updated balance and history entry.
- **Alternative flows** — A receipt adds units. A correction can increase or decrease on-hand units. A downward correction may reduce on-hand to exactly the reserved quantity.
- **Failure cases** — Reject invalid quantities, missing reasons, unknown SKUs, or any change that would put on-hand below reserved. A concurrent reservation can make a previously valid correction fail. A persistence failure leaves the balance, audit history, and outbox unchanged.
- **Acceptance criteria**
  - **Given** 10 units on-hand and 3 reserved, **when** the manager records a receipt of 5 units, **then** on-hand becomes 15, reserved stays 3, available becomes 12, and the adjustment has an audit entry and one outbox event.
  - **Given** 10 units on-hand and 3 reserved, **when** a manager submits a correction of minus 7 units, **then** it succeeds with zero available. **When** they then request a correction of minus 1 unit, **then** it fails without a balance, audit, or outbox change.
  - **Given** a downward correction competes with a reservation for the last available units, **when** both requests finish, **then** only results consistent with `0 <= reserved <= on_hand` are committed.

## US-07 · Create an order and reserve all lines

**Must-have · Store Staff · FR-02, FR-04, FR-05, FR-08, AC-03, AC-04**

As Store Staff, I want to reserve all items in a single-store order together so I can promise the whole order to the customer and safely retry an interrupted submission.

- **Preconditions** — Store Staff are authenticated and assigned to the selected store. The cart contains at least one distinct provisioned SKU with a positive whole-unit quantity per line. The client has an idempotency key for the submission.
- **Normal flow** — The user reviews and submits the cart. In one transaction, RetailFlow validates all lines, creates a `Reserved` order, adds all reservations, and writes the audit changes and one creation outbox event. The response includes the order ID and expiry timestamp.
- **Alternative flows** — After a lost response, the client resubmits the equivalent cart with the same scoped key. RetailFlow returns the original order ID. When stock is insufficient, the user keeps the cart, corrects the quantities, and submits it as a new attempt.
- **Failure cases** — Reject unknown or duplicate SKUs, invalid quantities, missing idempotency keys, or insufficient stock on any line. A key already bound to another cart in the same actor and store scope returns `409`. A failed order write reserves no stock and creates no order, audit history, or outbox event.
- **Acceptance criteria**
  - **Given** a two-line cart with enough stock for both SKUs, **when** Store Staff submit it, **then** both quantities are reserved, on-hand is unchanged, and one `Reserved` order is returned with its stored expiry timestamp.
  - **Given** the first line has stock and the second does not, **when** Store Staff submit the cart, **then** the response identifies the shortage, both inventory balances stay the same, and no order, audit entry, or outbox event is created.
  - **Given** 10 available units, **when** 20 concurrent one-unit requests submit different keys, **then** exactly 10 orders succeed and available ends at zero.
  - **Given** ten concurrent equivalent submissions share an actor, store, and key, **when** they complete, **then** they return one order ID and produce one set of reservations and one creation event. **When** a different cart later uses that key in the same scope, **then** it returns `409`.

## US-08 · Confirm fulfillment

**Must-have · Store Staff · FR-06, FR-08, AC-05**

As Store Staff, I want to confirm a pending order when it is fulfilled so on-hand stock reflects the units that left the store.

- **Preconditions** — Store Staff are authenticated and assigned to the order's store. The order is `Reserved`, its reservations exist, and the expiry timestamp is in the future.
- **Normal flow** — The user opens the order and confirms fulfillment. RetailFlow commits `Confirmed`, subtracts each line's quantity from both on-hand and reserved, and records the audit history and one terminal outbox event in the same transaction.
- **Alternative flows** — If the confirmation succeeded before the response was lost, repeating it returns `Confirmed` with the stock movement already recorded.
- **Failure cases** — A conflicting terminal action, an elapsed expiry timestamp, or loss of store access prevents confirmation. A failed transaction leaves the order and its stock effects as they were before the attempt.
- **Acceptance criteria**
  - **Given** 10 units on-hand and 3 reserved for the order, **when** Store Staff confirm before expiry, **then** the order becomes `Confirmed`, on-hand becomes 7, reserved becomes 0, available stays 7, and one terminal event is recorded.
  - **Given** the order is already `Confirmed`, **when** Store Staff repeat confirmation, **then** they receive `Confirmed` and no additional stock movement, audit entry, or event is created.
  - **Given** the reservation reaches its timestamp or cancellation commits first, **when** confirmation is attempted, **then** it returns `409` without a fulfillment stock change.

## US-09 · Cancel a pending order

**Must-have · Store Staff · FR-06, FR-08, AC-05**

As Store Staff, I want to cancel a pending order when it will not be fulfilled so other orders can use those units.

- **Preconditions** — Store Staff are authenticated and assigned to the order's store. The order is `Reserved`, its reservations exist, and the expiry timestamp is in the future.
- **Normal flow** — The user opens the order and submits cancellation. RetailFlow commits `Cancelled`, releases the reserved units for all lines, and records the audit history and one terminal outbox event in the same transaction.
- **Alternative flows** — A duplicate cancellation returns the existing `Cancelled` status. Staff can review the cancelled order in order history.
- **Failure cases** — Return `409` when confirmation or expiry has already won or the reservation has reached its expiry timestamp. A write failure leaves the order and reservations unchanged by the attempt.
- **Acceptance criteria**
  - **Given** 10 units on-hand and 3 reserved for a pending order, **when** Store Staff cancel before expiry, **then** the order becomes `Cancelled`, on-hand stays 10, reserved becomes 0, available becomes 10, and one terminal event is recorded.
  - **Given** cancellation has committed, **when** the same action is repeated, **then** it returns `Cancelled` and the original release remains the only stock movement from cancellation.
  - **Given** confirmation and cancellation race on a pending order, **when** both requests finish, **then** exactly one terminal state and its corresponding stock, audit, and event effects commit, and the losing action returns `409`.

## US-10 · Expire an overdue reservation

**Must-have · Store Staff and Viewer, performed by the Worker · FR-06, FR-07, FR-08, NFR-07, AC-05**

As Store Staff, I want overdue reservations to release automatically so customers can order the freed stock. As a Viewer, I want to see the resulting stock balance and `Expired` status.

- **Preconditions** — The order is `Reserved` with a stored expiry timestamp. The Worker can connect to PostgreSQL to perform the transition.
- **Normal flow** — At or after the stored timestamp, the Worker finds the overdue order and commits `Expired`, releases all reserved units, and writes the audit history and one terminal outbox event. The order and freed stock become visible on the next successful read.
- **Alternative flows** — After downtime, the Worker picks up overdue orders on restart. If two workers pick up the same order, or a manual terminal action was already committed before expiry, only the committed terminal action takes effect.
- **Failure cases** — An expiry attempt that fails before commit leaves stock and order state unchanged and can be retried. Once the timestamp is reached, manual confirmation and cancellation return `409` even if the Worker has yet to finish releasing the units.
- **Acceptance criteria**
  - **Given** a pending order with 3 reserved units, **when** a healthy Worker processes it at or after the stored deadline, **then** the order becomes `Expired`, reserved drops by 3, on-hand is unchanged, and the freed stock is visible within 60 seconds of the deadline.
  - **Given** an order is still `Reserved` at exactly its deadline, **when** Store Staff attempt to confirm or cancel it, **then** both actions return `409` and the Worker can expire the order.
  - **Given** orders became overdue during a Worker outage, **when** the Worker restarts and two attempts reach the same overdue order, **then** the order reaches `Expired` and produces one release, terminal audit history covering every affected SKU, and one terminal outbox event.

## US-11 · Review operational analytics

**Optional · Admin, Store Staff, Viewer · v1.0 optional dashboards**

As a Viewer, Store Staff member, or Admin, I want a scoped view of order statuses and available stock so I can spot reservation pressure without inspecting each order individually.

- **Preconditions** — The optional dashboard is enabled. The user is authenticated and has access to the selected stores. The user supplies a valid UTC start and end time for order counts.
- **Normal flow** — The user selects a store scope and time range. The dashboard shows counts by current order status for orders created from the start time inclusive to the end time exclusive. It also shows current on-hand, reserved, and available units by store and SKU as of the displayed snapshot time.
- **Alternative flows** — Admin can select more than one store. Store Staff and Viewers can filter to assigned stores only. A successful query with no matching orders displays zero counts for the selected period.
- **Failure cases** — Reject a reversed or zero-length time range and an explicit request for any out-of-scope store. If the query fails, show that analytics could not be loaded. Failed queries never produce a zero-count result.
- **Acceptance criteria**
  - **Given** Store A has one `Confirmed` and two `Expired` orders created within the range plus an order created exactly at its end, **when** a Viewer assigned to Store A queries that range, **then** the dashboard shows one confirmed and two expired and excludes the order at the end boundary.
  - **Given** a store/SKU balance contains 12 on-hand and 4 reserved, **when** the dashboard loads the stock snapshot, **then** it shows 12 on-hand, 4 reserved, 8 available, and the snapshot time.
  - **Given** a Viewer is assigned only to Store A, **when** they directly request analytics for Stores A and B, **then** they receive `403` with no aggregates for either store.
