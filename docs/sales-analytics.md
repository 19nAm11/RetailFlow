# Sales analytics data model

Sales analytics uses committed PostgreSQL records. The order grain is one row per `(order_id, store_id)` in `orders`. The line grain is one row per `(order_id, store_id, product_id)` in `order_items`. Each line stores the quantity and the USD unit price captured at order creation. `SalesAnalyticsQueries` aggregates the line facts once per order and calculates the report in a single SQL statement.

## Metrics

| Metric | Calculation | Timestamp used for the window |
| --- | --- | --- |
| Orders created | Count each created order once, regardless of its current status. | `created_at` |
| Reservations placed | Synonym for orders created. Each committed order begins with one reservation per line. | `created_at` |
| Units reserved | Sum ordered quantities across orders created in the window. This measures placement activity, including orders that later close. | `created_at` |
| Completed orders | Count each confirmed order once. | `closed_at` for `confirmed` |
| Completed sales (USD) | Sum `quantity × order_items.unit_price` across confirmed order lines. | `closed_at` for `confirmed` |
| Units sold | Sum line quantities across confirmed orders. | `closed_at` for `confirmed` |
| Cancelled orders | Count each cancelled order once. | `closed_at` for `cancelled` |
| Expired orders | Count each expired order once. The closure decision records the expiry. | `closed_at` for `expired` |
| Units released | Sum line quantities across cancelled and expired orders. Confirmation consumes held units and contributes to units sold. | `closed_at` for `cancelled` or `expired` |

Completed order count, sales amount, and units sold are all gated on confirmation. A confirmed order priced at zero still contributes a completed order and units sold. Accumulate exact decimal USD line amounts without intermediate rounding. The immutable `orders.total_amount` represents the sum of the original line totals. Catalog price changes leave prior order snapshots and their completed sales intact.

Reservation activity measures placements and releases during a period. Current held stock is reported by inventory balances. An overdue order continues to contribute no expiry or release until its expiry transition commits. An order created in one period and confirmed in another contributes activity to each period on its respective timestamp. Adding placement counts to closure counts would count the same order twice.

## Windows, filters, and grouping

- HTTP requests require 1 to 100 distinct store IDs and `StoreRead` for every selected store. A missing or unauthorized store yields a single `403` with no partial result. Historical rows remain attributable to their original store, including disabled stores within the caller's scope. The internal calculation treats duplicate IDs as a set. [Store authorization](authorization.md)
- Use half-open windows `[from, to)` with `from < to`. Sales, top products, and order summary require seconds, up to six fractional digits, and `Z` or a numeric zero offset. PostgreSQL stores `timestamptz` at microsecond precision. The internal `SummarizeAsync` calculation enforces the same precision and also converts nonzero offsets to UTC. [Npgsql timestamp precision](https://www.npgsql.org/doc/types/datetime.html)
- For local sales or summary windows, resolve each calendar boundary independently in the chosen IANA time zone and send the converted UTC instants. This preserves local days that span 23 or 25 hours. Use one reporting zone for all selected stores. Daily orders always uses UTC calendar dates and UTC midnight boundaries.
- The calculation returns combined totals for the selected stores. Use a single store ID for a store-specific total. Each metric applies its own lifecycle filter. Order counts are at order grain and line quantities and amounts roll up to that grain before the final aggregation. Empty windows return zero for every metric.

`GET /api/v1/analytics/sales` returns completed orders and sales in one aggregate over committed confirmed orders. It sums `orders.total_amount`, the immutable total of the original line snapshots. The confirmed-order index is scoped by store and confirmation time and includes the total. The broader PostgreSQL calculation covers the remaining metrics in this model. The existing order-summary endpoint is a creation-time operational report, and the event-driven `order_analytics` projection can lag authoritative records. [API contract](api-contract.md#analytics), [order analytics projection](database.md#order-analytics-projection)

`GET /api/v1/analytics/top-products` joins confirmed orders in the same store and confirmation window to their line snapshots. PostgreSQL groups across those stores by `product_id`, sums quantities and USD line amounts, and applies the limit after ranking. The result sorts by units sold descending, sales amount descending, then product ID ascending. [API contract](api-contract.md#analytics)

## Frontend contract

| Endpoint | Empty result and grouping |
| --- | --- |
| Sales | One combined object with `completedOrders: 0` and `completedSalesUsd: 0`. |
| Top products | An empty array. Nonempty rows combine stores by product ID and carry historical amounts. |
| Daily orders | An empty array by default. With `includeEmpty=true`, every selected UTC date appears in ascending order with zero counts on inactive dates. Each order contributes to its creation date under its current status, so a later closure can change an earlier bar. |
| Order summary | One row per requested store in request order, with zero counts for stores with no matching orders. The JSON field `pending` represents the same current reserved status that daily orders calls `reserved`. |

Sales and top products return exact decimal USD values as JSON numbers. A JavaScript binary64 `Number` can lose cents on valid large values. For exact rendering, comparison, or client-side aggregation, parse the original numeric token with a decimal-aware JSON parser and retain a decimal or integer cents value. Converting an already rounded `Number` to a decimal cannot recover the original cents. Treat daily `YYYY-MM-DD` values as UTC date labels, since conversion to local time can shift them to the preceding day. [RFC 8259 numbers](https://www.rfc-editor.org/rfc/rfc8259#section-6), [API contract](api-contract.md#analytics)

## Read consistency

| Read | Source and visibility |
| --- | --- |
| `GET /api/v1/analytics/sales` | Committed confirmed orders in the confirmation window. |
| `GET /api/v1/analytics/daily-sales` | Committed confirmed orders grouped by UTC confirmation date, with exact recorded USD totals. |
| `GET /api/v1/analytics/operations` | Committed outstanding holds and low-stock balances for the selected stores, read in separate statements. |
| `GET /api/v1/analytics/top-products` | Committed confirmed orders and their line snapshots in the confirmation window. |
| `GET /api/v1/analytics/daily-orders` | Committed orders grouped by UTC creation date and current status. |
| `POST /api/v1/analytics/orders/summary` | Committed orders in the creation window and their current status. |
| `GET /api/v1/inventory/replenishment` | Committed inventory and product records for the authorized store. Each page reflects its own PostgreSQL query snapshot. |
| `retailflow.order_analytics` | Event-driven PostgreSQL projection. Visibility follows outbox dispatch, RabbitMQ delivery, and the projection transaction. Rebuilds can repopulate it directly from an authoritative snapshot. |
| Cached store catalog detail | Optional Redis cache for eligible product display fields, read after store authorization. A rename can remain stale until invalidation or TTL expiry. Redis failure falls back to PostgreSQL. |

**Strong per query.** Analytics APIs have immediate visibility of writes committed on the PostgreSQL primary before each data query starts. Authorization and data reads are separate statements. An in-flight request can finish after a concurrent grant revocation, and a fresh request rechecks the grant. Dashboard panels, operations fields, and inventory pages can observe different commits. The analytics responses send `Cache-Control: no-store`. The dashboard labels when each response was loaded in the browser. [PostgreSQL Read Committed](https://www.postgresql.org/docs/current/transaction-iso.html#XACT-READ-COMMITTED), [store authorization](authorization.md)

**Eventual for the projection and optional catalog display cache.** The projection has no fixed lag bound. Retry exhaustion can require operator recovery. A rebuild installs a verified source snapshot, and subsequent deliveries keep it advancing. Reservation events must match the authoritative creation timestamp, and terminal events must match the stored status and closure timestamp. Redis can affect a display label loaded separately from the catalog. Sales amounts, inventory balances, and reservation authorization use PostgreSQL. [Projection rebuild](analytics-rebuild.md), [messaging reliability](messaging-reliability.md), [catalog cache design](catalog-cache-evaluation.md)

## Performance limits

| Path | Cost and limit |
| --- | --- |
| Sales | The partial confirmed-order index covers store, confirmation time, and total. The aggregate still reads all matches, and the API does not cap the window length. |
| Top products | The same confirmation filter narrows the join, but the database aggregates all matching lines and ranks products before applying the top-N limit. The API does not cap the window length. |
| Daily orders and order summary | Both can use the store and creation-time index. The 366-day daily limit bounds the response buckets, while summary has no time-span cap. Row scans still depend on order volume and store count. |
| Internal lifecycle calculation | The creation-or-closure predicate and per-order line rollup can be expensive over wide windows. This calculation currently has no HTTP route. |
| Projection rebuild | Staging, source verification, and comparison scan the business tables. Apply fences projection writers until the rebuild transaction finishes, so queue lag can grow during an apply. |

These costs follow from the query shapes and indexes. Production-scale plans and rebuild durations have yet to be measured. The separate catalog benchmark measured a throughput gain of 31.4% at 88.9% effective hits and a drop of 23.6% at 44.4% effective hits. That result supports keeping the catalog cache opt-in and does not establish a benefit for analytics aggregates. [Raw catalog benchmark and methodology](catalog-cache-benchmark.md)

## Consistency tests

The HTTP integration test computes expected results from committed orders and line snapshots while the projection is empty. It covers confirmed, cancelled, expired, and reserved orders, multiple stores, and adjacent half-open windows. The projection tests compare every projected order's identity, status, timestamps, and sales amount with the authoritative rows after duplicate and out-of-order delivery and after a verified rebuild.

The analytics review added regressions for sub-microsecond window bounds and for an otherwise valid retained reservation envelope with the wrong creation timestamp. The consumer rejects that delivery and writes neither a projection row nor a deduplication receipt. Use the rebuild's `check` mode to find drift from previously accepted deliveries. A verified rebuild can repair drift even when a deduplication receipt already exists. The HTTP parity test also verifies that a large valid total retains its final cent on the wire. [Projection rebuild checks](analytics-rebuild.md#preview-and-apply)

The broker integration test reports two scenarios. It measures from the successful order response and the first successful post-restart AMQP connection to the first database read that sees the reservation projection. It then confirms the order with the broker available and measures from the confirmation response to the first read that sees the confirmed projection. The test polls every 50 ms between reads. These timings describe observed visibility after HTTP responses, with polling and database read overhead. The exact commit-to-commit interval and production latency targets require separate measurement. [Broker test and reproduction](broker-outage-test.md)

In the recorded run, all 22 targeted integration tests passed using disposable PostgreSQL and RabbitMQ containers.

| Projection observation | Elapsed time |
| --- | ---: |
| Reservation visibility after the order response during the outage | 5.33 s |
| Reservation visibility after the first successful AMQP connection following restart | 1.62 s |
| Confirmation visibility after the confirmation response with RabbitMQ available | 0.54 s |

The timing events and test outcomes are recorded in `TestResults/sales-analytics/analytics-consistency.trx`.
