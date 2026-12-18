# ADR 0002 — PostgreSQL as the inventory source of truth

**Status** — Accepted for v1.0 design

## Context

RetailFlow needs one authoritative answer for what each store can promise. The system must reserve several SKUs together, keep reservations at or below on-hand stock, and reconcile balances with orders and audit history. Results previously shown in the UI may be stale by the time an order is submitted.

## Decision

Use PostgreSQL for the authoritative balance per store and SKU, order lines and state, idempotency bindings, audit records, and outbox events. Enforce row-local quantity bounds with database constraints and derive `available` as `on_hand - reserved`. Update balances and pending order quantities together and reconcile the cross-row invariant in tests. Use EF Core and Npgsql for persistence. Keep RabbitMQ, the browser, and any future cache outside the authority path for stock decisions.

## Alternatives

| Option | Assessment |
| --- | --- |
| Redis as the inventory authority | Offers fast access. A second store for durable order and audit data would require coordination across both systems to prove the same all-or-nothing behavior. |
| One event stream as the only source of stock state | Makes movement history central. It would add replay, projection lag, and consistency work for current per-store availability and multi-SKU orders. |
| Another relational database | Can provide equivalent constraints and transactions. Changing engines would add migration and provider work without a current requirement this stack cannot meet. |

## Consequences and tradeoffs

Order outcomes can be checked against committed balances and audit history in one database. Availability depends on PostgreSQL uptime and on capacity for contended writes. If PostgreSQL is unavailable, affected reads report a service error and writes cannot report success. Backups, recovery, migration discipline, query tuning, and indexes are part of operating this design.

## Revisit when

- Load tests show recurring database limits after query, index, pooling, and transaction tuning. Evaluate scoped read models or caching eligible reads before moving write authority.
- Confirmed multi-region or regulatory requirements cannot be met within a single authoritative PostgreSQL deployment. Any redesign must first demonstrate equivalent all-line reservation and reconciliation guarantees.

See the [inventory invariants](../business-rules.md#inventory-quantities-and-availability) and [persistence design](../architecture.md#persistence-and-transaction-boundaries).
