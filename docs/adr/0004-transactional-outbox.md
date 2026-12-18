# ADR 0004 — Transactional outbox

**Status** — Accepted for v1.0 design

## Context

A stock or order command must leave a corresponding event when it commits. Committing a database write and publishing to RabbitMQ are separate operations. The broker can be unavailable, or the publisher can stop after delivery and before recording success.

## Decision

Insert one logical outbox event in the same PostgreSQL transaction as each successful stock adjustment, order creation, or terminal transition and its audit history. The Worker claims pending rows with expiring leases, publishes outside the claim transaction, and marks delivery to the broker only after confirmed, routed publication. Retain a stable event ID across retries. Consumers commit their processing result and unique receipt together before acknowledging the message.

## Alternatives

| Option | Assessment |
| --- | --- |
| Publish directly before or after the business commit | Simpler happy path. Publishing before commit can emit an event for a rolled-back change. Publishing after commit can lose the event on a crash. |
| Distributed transaction spanning database and broker | Would require compatible participation and coordination across both systems. It would also put broker availability on the business write path. |
| Change data capture over an explicit outbox | Can replace polling while keeping the event contract. Adds infrastructure and responsibility for connector offsets, replay, and monitoring. |

## Consequences and tradeoffs

Business writes can succeed during a broker outage and leave durable events for later publication. Delivery is at least once, so duplicates are expected and the event ID is part of the contract. Leases, retries, cleanup policy, failure quarantine, and backlog age require operational ownership. The publisher and consumer can make progress at different rates, so published state does not establish downstream completion.

## Revisit when

- Polling and lease updates cause material database load or repeatedly miss the backlog recovery target after tuning batch sizes and indexes. Evaluate change data capture while preserving the atomic write and event IDs.
- A consumer needs ordered events or a larger replay window. Define the scope, retention, and recovery semantics before changing dispatch or storage.

See the [event flow](../architecture.md#synchronous-and-asynchronous-work) and [recovery targets](../non-functional-requirements.md#service-targets).
