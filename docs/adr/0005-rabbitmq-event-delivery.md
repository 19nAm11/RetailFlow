# ADR 0005 — RabbitMQ for asynchronous event delivery

**Status** — Accepted for v1.0 design

## Context

Committed stock and order events need asynchronous delivery with retries. RetailFlow has a low initial request rate, a separate Worker, and a consumer that records a durable processing result. It needs a routing and delivery mechanism with testable publish and acknowledgment behavior.

## Decision

Use RabbitMQ for integration events produced by the PostgreSQL outbox. Publish persistent messages to durable, bound queues with publisher confirms and unroutable-return handling. Consumers manually acknowledge after their database commit and use durable deduplication. RabbitMQ is outside the synchronous inventory transaction. The Worker discovers overdue orders in PostgreSQL so expiry does not depend on broker delivery.

## Alternatives

| Option | Assessment |
| --- | --- |
| Consume directly from a PostgreSQL job table | Reduces infrastructure for one consumer. It makes PostgreSQL responsible for consumer delivery and retry scheduling as well as business writes and provides no separate routing boundary. |
| Kafka-style event streaming | Fits long replay windows and retained streams for independent consumers. The current workload does not require the extra operational model or a stream as the system of record. |
| Managed cloud queue or broker | Could reduce broker operations in Azure. It would require new environment and integration-test arrangements and a review of routing, retry, and acknowledgment behavior. |

## Consequences and tradeoffs

RabbitMQ separates delivery from HTTP handling, and the same broker can run in Docker Compose and integration tests. This adds a privately networked service with credentials, queue policies, monitoring, and recovery procedures. Delivery can repeat. The consumer owns deduplication and must remain safe after a crash or redelivery. PostgreSQL remains the authority for inventory and orders.

## Revisit when

- The broker repeatedly misses delivery recovery targets after queue, consumer, and publishing tuning, or the operational burden motivates a managed equivalent.
- A confirmed requirement for long-term replay, retained streams, or broader consumer fan-out exceeds the existing queue design. Evaluate alternatives using failure and recovery tests before migration.

See the [Worker and RabbitMQ responsibilities](../architecture.md#runtime-topology) and [threat model](../threat-model.md#severity-and-threat-register).
