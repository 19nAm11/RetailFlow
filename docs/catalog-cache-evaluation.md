# Product catalog Redis evaluation

Keep Redis opt-in for store product details. The HTTP benchmark improved throughput at 88.9% effective hits and reduced throughput at 44.4%. The API authorizes each request against PostgreSQL and projects catalog fields with indexed point reads and bounded keyset pages. [Catalog HTTP benchmark](catalog-cache-benchmark.md), [catalog queries](../src/RetailFlow.Infrastructure/Persistence/PostgresProductCatalog.cs), [local Redis configuration](local-redis.md)

## Read patterns

| Read | Current behavior | Cache candidate |
| --- | --- | --- |
| Store product detail | `StoreRead` on the requested store, followed by a product primary-key lookup. The response contains global `id`, `sku`, and `name`. | Repeated positive lookups for popular products. The point query is cheap, so measure the application benefit before enabling. |
| Store catalog list | `StoreRead`, followed by a keyset page sorted by SKU or name with optional exact SKU, text search, and active status filters. The default page is 25, with a maximum of 100. | A repeated unfiltered first page could save more work per hit. Filters and deeper pages fragment the workload. The page cursor is scoped to the viewer and store. |
| Admin product detail and list | Admin and MFA checks, richer projections, optional active-state and text filters, and multiple sorts. | Keep on PostgreSQL for the initial trial. Admin reads include price and activation data and are commonly followed by edits. |
| Inventory, replenishment, authorization, or a stock write | PostgreSQL supplies balances, permissions, product activation, prices, and transaction results. | PostgreSQL remains authoritative for these paths. |

## Measured read cost

A local .NET probe used PostgreSQL 19.0 and Redis 8.12.0 in disposable Docker containers with persistent loopback connections. It seeded 50,000 synthetic products with the catalog's primary key and unique SKU index. The detail query cycled through 128 existing products. The page query read the first 26 rows by SKU and ID, including the lookahead for a 25-item page. Each mode measured 1,500 sequential requests after 200 warmups. A cache hit read and decoded the JSON DTOs. A forced miss performed a Redis lookup, a PostgreSQL read, and a synchronous Redis fill. The mixed case forced one miss in five.

| Query | Mode | p50 (ms) | p95 (ms) | p99 (ms) | PostgreSQL reads |
| --- | --- | ---: | ---: | ---: | ---: |
| Detail | PostgreSQL | 0.897 | 1.182 | 1.443 | 1,500 |
| Detail | 100% hits | 0.745 | 0.958 | 1.127 | 0 |
| Detail | 80% hits | 0.791 | 2.622 | 3.327 | 300 |
| Detail | Cold misses | 2.360 | 3.118 | 4.199 | 1,500 |
| First page | PostgreSQL | 0.900 | 1.268 | 1.766 | 1,500 |
| First page | 100% hits | 0.784 | 1.079 | 1.595 | 0 |
| First page | 80% hits | 0.811 | 2.708 | 3.366 | 300 |
| First page | Cold misses | 2.474 | 3.232 | 4.133 | 1,500 |

Warm hits saved about 0.2 ms at p95. The 80% hit run cut catalog query calls by 80% and roughly doubled p95 for both reads. These preliminary measurements cover the data read and DTO materialization with a synchronous fill. The subsequent endpoint benchmark measures authorization, concurrency, and two synthetic reuse patterns. Per-mode probe results are in `artifacts/catalog-cache-study/measurements.jsonl`. [Catalog HTTP benchmark](catalog-cache-benchmark.md)

## Opt-in store product detail cache

The implemented cache covers the store detail DTO on `GET /api/v1/stores/{storeId}/products/{productId}`. Each request runs `StoreRead` first. The current catalog is global, so authorized stores can share the same DTO. The key is `retailflow:<deployment>:catalog:v1:{product:<uuid>}:summary`, with a canonical lowercase UUID and a configured deployment namespace that identifies the database. If catalog fields become store-specific, include the effective store or catalog scope and change the key version. HTTP responses use `no-store`.

Store a UTF-8 JSON object with integer `schemaVersion` of `1` and string fields `id`, `sku`, and `name`. Validate the version, shape, expected ID, and a 4 KiB payload cap before serving it. Use a 60-second maximum lifetime with jitter between 45 and 60 seconds. Set the expiration in the same Redis `SET` as the value and keep it fixed on hits. Cache successful lookups only. A miss for an absent product goes to PostgreSQL so new products become visible immediately. [Redis SET expiration](https://redis.io/docs/latest/commands/set/)

For a later first-page trial, use `retailflow:<deployment>:catalog:v1:page:sku:asc:25` for the default unfiltered first page. Store the ordered DTOs and lookahead row for 15–30 seconds, then generate the next cursor in the request using its authorized store, viewer, and filters. A page containing a client-specific cursor would be unsafe to share. Extend the key with canonical selectors only if measured reuse warrants it. Keep search, nondefault sorts, and subsequent pages on PostgreSQL during the trial.

## Invalidation and fallback

- A successful product PATCH that changes data replaces the cached summary with a unique invalidation marker after PostgreSQL commits. This covers renamed products and future changes to fields included in the summary. A rollback or no-op leaves the entry eligible through its existing TTL. A later first-page trial would also invalidate after changes affecting page membership, sort order, or displayed fields.
- A fill compares the entry it read before the PostgreSQL query with the current Redis entry in one Lua operation. This lets an invalidation marker block a concurrent fill from an earlier query. The marker expires after two minutes. The positive-entry TTL is reduced by the time spent reading PostgreSQL. Missed invalidations, including updates performed outside the API, can leave stale display data until expiration. Redis eviction or restart can remove the marker and weaken the refill check. [Cache-aside consistency](https://learn.microsoft.com/en-us/azure/architecture/patterns/cache-aside)
- A miss, timeout, cache outage, eviction, or invalid JSON falls back to PostgreSQL. Each Redis operation has a 50 ms wait budget, and the client avoids queueing commands while disconnected. A failed fill or invalidation leaves the database result and write response intact. Failures emit debug logs with an operation and exception type. PostgreSQL failures use the API's established error handling. [Redis eviction](https://redis.io/docs/latest/develop/reference/eviction/)
- The cache uses one lazily connected Redis client per API process and is disabled by default. Use a bounded Redis memory budget and treat eviction as a normal miss. If a workload test shows stampedes, assess coalescing concurrent fills before widening the rollout.

## Reservation and authorization boundary

Resolve store access against PostgreSQL before reading the cache. Order creation authorizes the actor, locks and checks the store, reads active product prices from PostgreSQL under a lock, and reserves stock with a conditional PostgreSQL update inside the business transaction. That update checks `on_hand - reserved >= quantity` on the row being changed. Cached balances, displayed availability, and cached catalog metadata cannot grant access, determine the order price, or authorize a reservation. [Order pricing](../src/RetailFlow.Infrastructure/Persistence/PostgresOrderPricing.cs), [Inventory reservation](../src/RetailFlow.Infrastructure/Persistence/PostgresInventoryReservation.cs)

## Implementation criteria

- Sample endpoint volume, repeat-key rate over the proposed TTL, database statement latency, and catalog write frequency using representative traffic. Track hit, miss, bypass, timeout, and invalid-payload counts, endpoint p50/p95/p99, and PostgreSQL catalog query rate and CPU without tagging metrics with viewer, store, or product IDs.
- Compare disabled and enabled configurations under the same request mix, concurrency, topology, and read/write rates. Run warm-cache, cold-cache, post-update, and Redis-down scenarios. Include authorization and a representative mix of hits and misses in the endpoint timings.
- As a proposed pilot bar, require at least 80% hits and either a 15% improvement in endpoint p95 or a 30% decrease in PostgreSQL catalog query rate. Require normal p99 and Redis-down p95 to stay within 10% of their uncached baselines. Validate the freshness window with the catalog owner and verify that Redis outage keeps authorized reads usable.
- Verify membership revocation on a warmed entry, cross-store scope, post-commit rename, concurrent fill and invalidation, malformed data and version changes, TTL expiry, and identical reservation and pricing outcomes with Redis unavailable or stale. Treat the point-read trial and any later list-cache trial as separate enablement decisions.
