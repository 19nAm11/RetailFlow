# Inventory query review

Reviewed 2026-12-22 against [TH-05 / ST-05](threat-model.md). No request value was found concatenated into inventory SQL or used as an SQL identifier, expression or ordering clause. No production SQL, lock order, isolation level or schema change was needed.

## Query boundaries

Paths below are relative to [persistence](../src/RetailFlow.Infrastructure/Persistence/).

| Path | Value binding and transaction behavior |
| --- | --- |
| `PostgresInventoryPersistence` reads, `PostgresTextSearch` | LINQ scopes balances and movement lookups to a store. Exact SKU, IDs, search pattern, time boundaries and keyset positions are values. Name and SKU use a fixed collation and ILIKE escape character. Backslash, percent and underscore are escaped before adding the substring wildcards. Binding protects the SQL structure. Escaping preserves literal matching. |
| `PostgresInventoryPersistence` adjustments and thresholds | Interpolated EF SQL binds IDs for store and balance locks. Adjustments also lock the product and initialize missing stock with a parameterized insert, conflict handling and a second locked read. Tracked changes bind threshold, quantities and audit text through SaveChanges. Movement and adjustment outbox records commit with the balance. |
| `IdempotencyExecutor`, `PostgresOrderCreation`, `PostgresOrderPricing` | Claim and completion use interpolated EF commands. The actor, store, operation, key and request hash are data. Pricing binds the product ID array with ANY and locks products in PostgreSQL UUID order. Order creation uses that order for balance updates. |
| [PostgresInventoryReservation](../src/RetailFlow.Infrastructure/Persistence/PostgresInventoryReservation.cs) | Requires a positive quantity and an explicit transaction. One conditional UPDATE increments reserved, checks available stock and returns the resulting row. Both uses of quantity and both IDs are bound. No row means unavailable stock. A later line failure rolls back earlier reservations with the order. |
| `PostgresOrderClosure` | Confirm and cancel use a fixed order lock query. Expiry selects another fixed template with SKIP LOCKED and binds scan cutoff, cursor and limit in the candidate query. Stock locks use a bound store and product ID array ordered by product ID. LINQ verifies held units under lock before saving terminal effects. |
| `OrderTransactionStrategy`, `PostgresOutbox`, `PostgresOutboxDispatch` | Raw timeout and database clock statements have no input. Outbox staging uses the transaction's EF context. Dispatch uses positional parameters and named Npgsql parameters. Its concatenated SQL fragments are fixed in source. |
| `SalesAnalyticsQueries`, `PostgresAnalyticsRebuild` | Dashboard stock reads use scoped LINQ with fixed ordering. Rebuild checks use fixed SQL including a constant projection comparison. Audit metadata uses named parameters. Neither changes inventory. |

The [movement link migration](../src/RetailFlow.Infrastructure/Persistence/Migrations/20261210072138_AddOrderReservedEvent.cs) inserts a predicate into a trigger definition. Both migration directions supply source literals. The separate [development seed](../scripts/seed-dev-data.sql) quotes table identifiers from the PostgreSQL catalog with `%I` inside the guarded demo database. It takes no HTTP sort or filter input.

## Sorting and filters

The [inventory endpoints](../src/RetailFlow.Api/Inventory/) reject unsupported query keys and values. Sort strings select fixed LINQ branches. The API does not interpret client expressions.

| Read | Sort choices | Filter handling |
| --- | --- | --- |
| Store stock, low stock, replenishment | `sku`, `-sku`, `name`, `-name` | Normalized SKU and literal search. Low stock and replenishment additionally take store ID and optional product ID. Fixed comparisons use available units at or below threshold for low stock and strictly below for replenishment. |
| Movement history | `occurredAt`, `-occurredAt` | Typed store, product and order IDs, inclusive start and exclusive end. Receipt, correction, reserve, confirm, cancel and expire map to fixed kinds and worker predicates. |
| Related order lists | `createdAt`, `-createdAt` | Typed store and timestamp filters. Reserved, confirmed, cancelled and expired map to enum values. |

Keep new sort fields behind explicit branches and include a stable ID tie-breaker. Treat decoded cursor values and previously stored text as data even after successful validation.

## Regression evidence

[Inventory SQL tests](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.InventorySql.cs) use the HTTP test host and migrated PostgreSQL. A [test interceptor](../tests/RetailFlow.IntegrationTests/SqlCapture.cs) observes actual EF reader and non-query commands in memory. It checks literal search and continuation keys, rejected query fragments before stock reads, first receipt and audit text, idempotency writes, array binding, guarded reservations and final confirmed balances. Other paths above were reviewed in source. The interceptor does not inspect direct Npgsql calls.

With Docker available and external test database overrides unset, run the focused checks from the repository root.

```powershell
dotnet test tests/RetailFlow.IntegrationTests -c Release --filter 'FullyQualifiedName~InventorySql'
```

On 2026-12-22 local time the Release build and whitespace verification passed. The selected PostgreSQL 19 regression run passed 165 tests including all four above, with zero failures or skips. The two overlapping cart scenarios passed with seeds 1701 and 4103. Each of three independent trials with 500 distinct orders against 100 units produced 100 accepted, 400 insufficient stock, zero unexpected outcomes and zero oversold units. PostgreSQL ended each trial with 100 on hand, 100 reserved and zero available.

Local run artifacts are `TestResults/inventory-sql/regression.trx` and `TestResults/order-concurrency/orders-500-ff210b4a350f489a8d58cf50b508b57b.json`. These checks cover the selected paths on disposable databases.
