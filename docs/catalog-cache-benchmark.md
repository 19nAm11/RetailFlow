# Catalog HTTP benchmark

Keep Redis opt-in for store product details. At 88.9% effective hits, Redis improved throughput by 31.4%, lowered detail p95 by 23.3%, and reduced PostgreSQL CPU per request by 28.2%. At 44.4% hits, throughput fell by 23.6% and detail p95 rose by 10.7%, even with fewer catalog reads. The high-reuse result justifies a pilot for traffic with demonstrated reuse. The wider trace argues against general enablement. Verify real hit rates, Redis-down latency, and freshness before rollout.

## Results

The December 16, 2026 run completed all 192,000 measured requests successfully. An initial 28,800-request pilot showed the same throughput direction in both workloads. Each row below pools two 24,000-request phases. Detail hit rates use only eligible requests. Throughput includes both detail and list requests.

| Workload | Redis | Requests/s | All-request p50 / p95 / p99 (ms) | Detail p50 / p95 / p99 (ms) | Detail cache hit rate | PostgreSQL catalog reads |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| High reuse | Off | 2,428 | 4.62 / 7.54 / 12.36 | 4.60 / 7.52 / 12.36 | Bypassed | 48,000 |
| High reuse | On | 3,190 | 3.18 / 5.70 / 7.35 | 3.15 / 5.77 / 7.42 | 88.9% | 9,600 |
| Wider mix | Off | 2,785 | 3.86 / 6.43 / 14.75 | 3.85 / 6.40 / 14.72 | Bypassed | 48,000 |
| Wider mix | On | 2,126 | 4.50 / 6.99 / 9.09 | 4.69 / 7.09 / 9.20 | 44.4% | 28,800 |

Every row also recorded 48,000 PostgreSQL authorization queries. Including those queries, the high-reuse workload reduced measured PostgreSQL statements by 40% and the wider mix by 20%. The list route's query count held steady at 4,800 in every row. Both high-reuse repetitions gained throughput, and both wider-mix repetitions lost throughput. Paired numbers and list-specific percentiles are available in `comparison.json`.

| Workload | Redis | API and client CPU (ms/1k requests) | PostgreSQL CPU (ms/1k) | Redis CPU (ms/1k) | API and client / PostgreSQL / Redis memory (MiB) |
| --- | --- | ---: | ---: | ---: | ---: |
| High reuse | Off | 1,833 | 750 | 7 | 192.2 / 246.4 / 87.3 |
| High reuse | On | 1,054 | 539 | 32 | 196.0 / 245.8 / 87.5 |
| Wider mix | Off | 1,249 | 716 | 6 | 205.1 / 247.1 / 87.6 |
| Wider mix | On | 1,258 | 660 | 50 | 191.6 / 246.1 / 89.5 |

Redis added CPU work on both traces. The PostgreSQL CPU savings were much larger on the high-reuse trace. Both modes share the same Redis process during the benchmark, so the Redis memory snapshots include keys from earlier phases that were still within their TTL.

## Method

The benchmark runs the RetailFlow API on Kestrel against migrated PostgreSQL 19.0 and Redis 8.12.0 containers. It seeds 50,000 products, four stores, and a Viewer with access to all four stores. A signed synthetic bearer token uses the API's JWT validation with a test OIDC discovery backchannel. All measured requests run the production `StoreRead` database check. The HTTP client and Kestrel share a Windows host process and communicate over loopback. [Kestrel benchmark host](https://learn.microsoft.com/en-us/dotnet/api/microsoft.aspnetcore.mvc.testing.webapplicationfactory-1.usekestrel?view=aspnetcore-10.0)

Each phase sends a fixed trace of 24,000 requests at 12 concurrent clients. Store product details account for 90% of requests, and the default catalog first page accounts for 10%. The high-reuse trace cycles through 96 warmed products for eight out of every nine detail reads. The wider trace uses those warmed products for four out of every nine detail reads. The remaining detail reads use distinct existing product IDs. Every phase warms the same 96 products and runs another 120 warmup requests. Redis-enabled phases use a fresh key namespace. PostgreSQL and Redis stay running on the same two-CPU, 512 MiB container allocations for both modes.

Each workload runs twice in each mode with balanced order. The analysis checks that the request traces match across repetitions and modes. Latency measures the elapsed time from issuing a request to buffering the body. Percentiles pool both runs for each workload and mode. Throughput divides total completed requests by the sum of measured phase times. Effective Redis hits count successful eligible detail reads that skipped the PostgreSQL product-detail query. Each request includes token validation and authorization. The list route does one PostgreSQL catalog read per request in both modes.

CPU figures use the change in each container's cgroup CPU counter and the combined Kestrel and load-generator process CPU time. They are normalized per 1,000 requests. The benchmark also saves before-and-after memory snapshots and Redis server counters. Container memory is the raw cgroup value, which includes page cache. The reported memory figures are phase-end snapshots. [Docker resource metric definitions](https://docs.docker.com/engine/containers/runmetrics/)

## Limits

- The synthetic product reuse rates are two workload scenarios. Live endpoint traffic, product change frequency, deployment network latency, and Redis outages need their own measurements.
- Throughput is achieved rate under fixed concurrency. A production capacity or fixed-arrival-rate claim requires a separate test. Process CPU includes the client, and container snapshots include background activity. Redis stayed running in both modes, so the deployment cost of provisioning Redis for a new environment is outside the comparison.
- The tested routes were store product detail and the default first list page. The benchmark uses a read-only catalog. Admin catalog, search, updates, and stock operations have different workloads. [Cache design and rollout criteria](catalog-cache-evaluation.md)

## Reproduction

Run from the repository root with Docker Desktop running Linux containers. The [benchmark harness](../benchmarks/catalog-http-benchmark) creates a fresh local results directory. Pass its printed path to the summarizer. Historical raw measurements and archives are local test artifacts and are excluded from Git.

```powershell
dotnet build benchmarks/catalog-http-benchmark/CatalogBenchmark.csproj -c Release
pwsh -NoProfile -File benchmarks/catalog-http-benchmark/run.ps1
node benchmarks/catalog-http-benchmark/summarize.mjs "<directory printed by the runner>"
```

The runner provisions and removes its own loopback containers. Use the directory printed by the runner to summarize a new run. The recorded full run is under `TestResults/catalog-cache-benchmark/20261216-013830-bb67a7c3` and the pilot is under `TestResults/catalog-cache-benchmark/20261216-002257-3a619d03`. Each directory contains one JSONL file per phase with individual request timings and response statuses, plus phase summaries, raw resource counters, image identifiers, the API assembly hash, settings, and the console log. The summarizer validates the traces and writes `comparison.json`. The archive at `TestResults/catalog-cache-benchmark/catalog-http-20261216-013830-bb67a7c3.zip` contains both runs and the harness source.
