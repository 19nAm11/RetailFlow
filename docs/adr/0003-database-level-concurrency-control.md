# ADR 0003 — Database-level concurrency control

**Status** — Accepted for v1.0 design

## Context

Multiple API replicas and the Worker can act on the same inventory or order concurrently. A reservation can race another order or a downward correction. Confirmation, cancellation, and expiry can race for one order. The system must evaluate the expiry deadline after waiting for competing writes.

## Decision

Use PostgreSQL `READ COMMITTED` transactions with explicit row locks for contested writes. Lock the existing order first during a terminal transition, then lock affected inventory rows in stable SKU order within the store. Initialize a missing balance through an atomic insert-on-conflict path. Evaluate the current state and database time after acquiring the necessary locks, and apply all effects in the same transaction. Use uniqueness constraints for scoped create keys, and keep external I/O outside these transactions.

### Inventory writes

Receipts, corrections, and reorder-threshold updates use a single `READ COMMITTED` transaction. Acquire the active store's `FOR SHARE` lock first. Receipts and corrections then take `FOR KEY SHARE` on the product to protect its identity. Each write takes `FOR NO KEY UPDATE` on the inventory row for `(store_id, product_id)`. Because these writes modify quantities or settings, the row's key stays fixed. The balance lock serializes competing writers through commit or rollback and is compatible with the `FOR KEY SHARE` lock used by foreign-key checks. [PostgreSQL row-level lock modes](https://www.postgresql.org/docs/current/explicit-locking.html#LOCKING-ROWS)

After a wait, PostgreSQL locks the latest committed version of the balance at `READ COMMITTED`. If the balance was absent, receipt and correction transactions attempt `INSERT ... ON CONFLICT DO NOTHING` and lock the resulting row in a separate statement. The write calculates its next quantity and checks it against the locked balance, including reserved units. PostgreSQL independently enforces `on_hand >= 0`, `reserved >= 0`, and `reserved <= on_hand`. A rejected reduction leaves no movement. A successful receipt or correction commits the balance, movement, and outbox event together. [PostgreSQL Read Committed behavior](https://www.postgresql.org/docs/current/transaction-iso.html#XACT-READ-COMMITTED)

The lock protects one store/product balance across API replicas. Any additional writer that changes quantities must make its stock decision after locking the same balance or use a conditional update based on the current row. A plain inventory query is a point-in-time read. Workflows that make decisions across several balances must lock all of them in a consistent order.

After an uncertain reorder-threshold commit, recovery checks the current value under the balance lock. A matching threshold completes the request, and a different threshold produces an update conflict. A PostgreSQL serialization or deadlock error during commit confirms the transaction was aborted and permits a fresh attempt. [EF Core commit failure handling](https://learn.microsoft.com/en-us/ef/core/miscellaneous/connection-resiliency#transaction-commit-failure-and-the-idempotency-issue)

### Lost update example

Start with 10 units on hand and 3 reserved. Two `READ COMMITTED` transactions each run a plain `SELECT` and see 10. The first adds 5 in application memory and commits `UPDATE ... SET on_hand = 15`. The second adds 7 to its saved snapshot and commits `UPDATE ... SET on_hand = 17`. Each update satisfies the quantity constraints and the second overwrites the first receipt. With the balance lock, the second writer reads 15 after the first commits and the final balance is 22 on hand and 3 reserved.

The PostgreSQL tests reproduce the 17-unit lost update in an isolated database. The service tests synchronize two independent connections before the balance-lock statement and verify successful receipts, compatible reductions, competing reductions at the reserved boundary, and mixed corrections. They reconcile the final balance with committed movement and outbox records. The check-constraint tests exercise both inserts and updates.

```powershell
dotnet test tests/RetailFlow.IntegrationTests/RetailFlow.IntegrationTests.csproj --configuration Release --filter 'FullyQualifiedName~InventoryApplicationTests|FullyQualifiedName~InventoryPersistenceTests'
```

## Alternatives

| Option | Assessment |
| --- | --- |
| Optimistic version checks and retries | Can be effective when conflicts are rare. A multi-item transaction must retry the entire command when any item changes, which can amplify work under hot-SKU contention. |
| Serializable transactions for all commands | Can protect broader invariants. It requires handling serialization failures across every use case even when the current contested rows are known. |
| In-process locks or Redis leases | Can coordinate selected callers, but an in-process lock covers only one host and a remote lease adds a separate coordination failure mode. PostgreSQL still has to protect the persisted state. |

## Consequences and tradeoffs

The API and Worker share the same concurrency rules across replicas. A hot SKU can increase lock wait and end-to-end latency. Consistent lock order reduces deadlock risk. Handle confirmed transient rollbacks with bounded whole-transaction retries. After an ambiguous commit, resolve order writes through idempotency or recorded state, and avoid blind stock adjustment retries. Verify last-unit contention, correction races, and the exact expiry boundary with real PostgreSQL.

## Revisit when

- Repeated k6 or contention tests miss the latency targets and database measurements identify lock wait or deadlock retries as the cause after transactions have been shortened.
- A new invariant depends on predicates or rows outside the current lock set. Re-evaluate the protection before enabling the workflow, including conditional updates or serializable isolation where appropriate.

See the [transaction boundaries](../architecture.md#persistence-and-transaction-boundaries) and [correctness checks](../non-functional-requirements.md#hard-requirements-for-correctness-reliability-and-security).
