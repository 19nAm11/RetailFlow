# Rebuild order analytics

Reconstruct `retailflow.order_analytics` directly from PostgreSQL. `orders` stores the current lifecycle status, transition times, store, and immutable USD total. `order_items` stores the quantities and prices needed to verify that total. Inventory balances, reservations, and linked movements supply independent checks on stock effects. A pending order projects as reserved, and only confirmed orders contribute sales, dated at confirmation.

Replay is useful for retrying a retained delivery. Version 1 envelopes omit prices, the consumer needs the original outbox row, and historical envelopes can be absent or use the old `order.created` name. Existing receipts also suppress duplicate effects, even if a projection row has gone missing. A full rebuild uses persisted business records and can recover orders whose original envelopes are gone. A matching outbox row supplies `last_event_id` when available. The append-only `order_events` table remains the source for historical lifecycle transitions. [Database schema](database.md#order-analytics-projection), [individual event recovery](event-recovery.md)

## Preview and apply

Apply the `AddAnalyticsRebuild` migration using the normal migration process. The command runs separately from Worker services and connects only to PostgreSQL. Use the `retailflow_rebuild` login from [infrastructure access](infrastructure-access.md#postgresql-role-matrix). Supply `Database__ConnectionString` from the maintenance secret store for the intended primary. `check` needs schema usage, database `TEMP`, and `SELECT` on `orders`, `order_items`, `inventory`, `stock_reservations`, `inventory_movements`, `outbox_events`, and `order_analytics`. For `apply`, additionally grant `INSERT`, `UPDATE`, and `DELETE` on `order_analytics`, and `INSERT` on `analytics_rebuild_runs`. Use a dedicated connection for each environment and verify the reported database and database login before applying.

```powershell
dotnet build src/RetailFlow.Worker -c Release
$worker = 'src/RetailFlow.Worker/bin/Release/net10.0/RetailFlow.Worker.dll'
dotnet $worker rebuild-analytics check
```

Review `Consistent`, the counts below, and `ProjectionDifferences`. Compare `Orders`, `ConfirmedOrders`, and `CompletedSalesUsd` with the expected business totals for the snapshot. `ProjectionDifferences` is the number of missing, extra, or changed projection rows, including differences in retained event IDs. A successful preview can report differences. Each invocation reads a fresh snapshot.

```powershell
$database = '<exact PostgreSQL database name>'
dotnet $worker rebuild-analytics apply $database CHG-1042
```

`apply` takes a lock that serializes rebuilds and fences analytics writes before taking the source snapshot. Ordinary analytics readers can continue. The command stages rows in a private temporary table under `REPEATABLE READ`, reruns all validations, and changes only projection rows that differ. PostgreSQL commits the projection and its audit record together after a final comparison to staging. The lock wait is capped at three seconds per acquisition and the command has a two-minute deadline. On interruption, check the audit table by run ID before retrying. Deliveries for subsequent order changes can update the projection through the normal consumer. [PostgreSQL isolation](https://www.postgresql.org/docs/19/transaction-iso.html), [table locks](https://www.postgresql.org/docs/19/explicit-locking.html#LOCKING-TABLES)

### Read the report

| Field | What it checks |
| --- | --- |
| `OrderMismatches` | Each order has a staged row at the same store, with the expected lifecycle status and times. The order total equals the sum of item quantity times snapshotted unit price. Only confirmed rows carry that amount. |
| `InventoryMismatches` and `MissingActiveReservations` | Each store and SKU balance has valid quantities, and its reserved units equal the quantities of pending order items. Every pending item has a reservation row. |
| `TerminalMovementMismatches` and `MissingTerminalMovements` | Linked terminal movements match the order state, transition time, and item quantity. Confirmation consumes on-hand and reserved units. Cancellation and expiry release reserved units. An absent movement counts as a failure when the order has linked movement history. |
| `UnverifiedTerminalItems` and `MissingEventIds` | Diagnostic counts for terminal items without linked movement evidence and orders without retained event IDs. Older data can contribute to both counts. Review unexpected values against the database's history. |

Exit `0` means the checks passed. On apply, `Applied: true` records a committed run, including a repeat run with zero differences. Exit `1` means a check failed or an operation was interrupted. Exit `2` indicates invalid command usage. A successful apply writes one append-only row to `retailflow.analytics_rebuild_runs` with the run ID, snapshot and completion times, operator, ticket, database login, snapshot identifier, and validation counts. Keep the command output and exit code in the change ticket for previews and unsuccessful attempts. Capture the run ID from the start log to look up uncertain commits.

Capture the privileged stdout report separately from the routine stderr diagnostics. The report identifies the database and login. Limit access to authorized maintenance reviewers. [Report handling](operational-logging.md#audit-and-report-boundaries)

```sql
SELECT run_id, snapshot_at, completed_at, operator_name, ticket, report
FROM retailflow.analytics_rebuild_runs
WHERE ticket = 'CHG-1042'
ORDER BY completed_at DESC;
```
