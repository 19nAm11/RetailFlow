# ADR 0001 — Modular monolith with a separate Worker

**Status** — Accepted for v1.0 design

## Context

An order can include multiple SKUs, and each reservation must commit with the order, audit history, and outbox event. Inventory and order workflows therefore need a shared transaction boundary. The API handles user requests while expiry and event delivery must progress independently of browser traffic.

## Decision

Organize Access, Stores and Catalog, Inventory, and Orders as modules inside one backend application. Keep Domain, Application, and Infrastructure boundaries. Use an ASP.NET Core API host and a separate .NET Worker host that share Application, Domain, Infrastructure, and PostgreSQL. Expiry invokes Application directly in the Worker. It needs no API round trip. Define module write ownership and route cross-module writes through explicit application operations.

## Alternatives

| Option | Assessment |
| --- | --- |
| Separate services for inventory and orders | Allows independent releases and scaling. Splitting the data owners would require a new consistency protocol and a design for partial reservations or compensation. |
| Single API host with hosted background tasks | Simplifies deployment. Worker work would share API capacity and lifecycle, and scaling or restarting the API would also affect expiry and publishing. |
| Monolith without module boundaries | Needs less organization initially. Overlapping write paths would make it harder to verify where stock and access invariants are enforced. |

## Consequences and tradeoffs

One PostgreSQL transaction covers order and inventory changes, and the Worker can scale separately from the API. Both hosts still require compatible code and migrations during deployment. Shared persistence also makes accidental coupling easy. Keep module interfaces narrow and verify dependency direction in CI. Deploying and monitoring two hosts adds operational work.

## Revisit when

- Deployments are repeatedly blocked by unrelated changes across modules, and an independently owned slice has a stable interface and a clear data boundary.
- Profiling shows that resource contention persists after tuning the database and independently scaling the existing hosts. Confirm that a proposed split can preserve the order invariants before extracting it.

See the [architecture](../architecture.md#modules-and-dependency-direction) and [business rules](../business-rules.md#idempotency-and-multi-item-atomicity).
