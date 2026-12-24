# API request limits

## Defaults

Each API process maintains its own one-minute fixed windows. A new bucket starts on first use. The limiter rejects excess requests immediately without queueing. Values are starting budgets for retail staff workflows, not measured capacity guarantees.

| Configuration key | Requests per minute | Applies to |
| --- | ---: | --- |
| `RateLimits__Peer` | 1,200 | Direct network peer before JWT validation, across non-probe requests |
| `RateLimits__Probes` | 120 | Direct peer across live and ready checks, including both health aliases, separate from business traffic |
| `RateLimits__Anonymous` | 120 | Direct peer after authentication when no valid identity was established, including missing and invalid tokens |
| `RateLimits__Profile` | 60 | Validated subject calling `GET /api/v1/users/me` |
| `RateLimits__Onboarding` | 20 | Validated subject calling `POST /api/v1/users/onboarding` |
| `RateLimits__OrderCreation` | 60 | Validated subject calling `POST /api/v1/orders`, including replays |
| `RateLimits__Reads` | 600 | Other GET and HEAD requests per validated subject |
| `RateLimits__Writes` | 120 | Remaining methods per validated subject, including adjustments, administrative writes, order closure and POST summaries |

Set these API environment variables or use the equivalent `RateLimits` configuration section. For example, `RateLimits__OrderCreation=30` allows 30 attempts per subject per instance per window. Values must be integers from 1 through 1,000,000. Unknown keys in the section fail startup. Restart all instances after changing settings. Monitor 429s by route template and status alongside latency, login failures and pending stock by store before tuning.

## Enforcement and responses

- Transport checks and CORS run first. Preflights handled by CORS terminate there. The peer budget protects token processing, including discovery. Malformed requests rejected by initial body or query conventions spend a peer permit. Health probes use only their own peer budget. Readiness still requires its configured network.
- Other requests that reach authentication also spend one subject or anonymous permit **before** database-backed authorization, binding and business logic. A denied or invalid attempt can consume a permit. A valid JWT subject under the configured single issuer shares each operation budget across tokens, stores, keys and route variants. The limiter never trusts a body, token text, forwarded header or query value as an identity.
- Below the limits, authentication and authorization still return the usual 401 and 403. When exhausted, the API returns **429** with `Retry-After` in positive whole seconds, `Cache-Control: no-store`, `X-Correlation-ID` and `application/problem+json` with code `rate-limit-exceeded`. A rejection may precede authentication. It reveals nothing about account eligibility. The delay estimates the rejecting bucket's recovery. Another bucket may still be exhausted.
- Wait at least the indicated delay, add jitter and bound retries. Reuse the same order key and payload for the same intent, especially following an ambiguous earlier attempt. A 429 does not consume an idempotency key or mutate business state. Do not automatically replay unsafe writes without idempotency protection.
- The body maximum is **65,536 bytes**. The API checks the declared length and Kestrel enforces the stream limit during reads. Oversize bodies return 413 when this check is reached. Apply matching limits at ingress. An upstream server may return its own error first. Orders also allow at most 50 lines. [Pagination validation](../src/RetailFlow.Api/Http/QueryValues.cs) accepts a single `limit` of 1–100, using 1–3 ASCII digits. Lists default to 25 and top products to 10. Invalid limits produce 400. Continue using the returned cursor with unchanged options.

## Deployment and correctness

A client reaching three replicas can receive **up to 180 order attempts across three fresh 60-permit buckets**. Windows are independent, bursts can straddle resets, and restarts clear local state. This is neither a rolling-minute ceiling nor a cap on outstanding reservations. Multiple people sharing a proxy or NAT can exhaust the same peer budget. The API uses the connection address, normalizes IPv4-mapped addresses and shares an unknown-peer fallback. It does not interpret client-supplied forwarding headers. Keep proxy trust restricted to known hops. [ASP.NET Core proxy guidance](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/proxy-load-balancer?view=aspnetcore-10.0)

For a deployment-wide quota, enforce an additional shared policy at trusted ingress or an atomic shared limiter. Protect the origin from direct access. Apply IP controls at the edge and use only verified identities for subject limits. Monitor saturation and test across replicas, including failover. A distributed quota and per-store pending-stock caps are outside this implementation. Provider-hosted sign-in, password recovery, MFA and token issuance go directly to the identity provider. Configure and verify provider throttling separately. Local Keycloak enables brute-force protection. The API cannot throttle traffic it never receives. [ASP.NET Core rate limiting](https://learn.microsoft.com/en-us/aspnet/core/performance/rate-limit?view=aspnetcore-10.0)

**PostgreSQL remains responsible for stock correctness.** Concurrent admitted orders still require authorization, transactional idempotency and atomic conditional inventory updates. Insufficient stock produces 409. Order creation has a separate budget from confirmation and cancellation, though the peer budget still applies. The expiry Worker uses the database independently of HTTP limits.

## Regression evidence

On 2026-12-23 a temporary Release Kestrel host bound only to loopback ran with `RateLimits__Anonymous=1` and inert database and issuer settings. Two unauthenticated requests to `GET /api/v1/users/me` returned 401 and 429 with `Retry-After: 60`. After waiting 61 seconds the same request returned 401 again. This manual check covered local replenishment only.

- [API and database tests](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.RateLimits.cs) exercise concurrent distinct keys, two independent hosts with one database, rejected write snapshots, separate caller and operation budgets, and Kestrel chunked requests.
- [HTTP and OpenAPI tests](../tests/RetailFlow.IntegrationTests/HealthAndOpenApiTests.cs) cover configuration, spoofed headers, health alias isolation and 429 response documentation. [Provisioning tests](../tests/RetailFlow.IntegrationTests/UserProvisioningTests.cs) check the default onboarding boundary.
- The [500-order race](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.CheckpointFAcceptance.cs) and [overlapping carts](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.OverlappingCarts.cs) give the test subject exactly the scenario's request count. This ensures every attempt reaches stock arbitration. The [k6 capacity harness](k6-baseline.md) uses its own budgets. Neither fixture changes normal application defaults.
