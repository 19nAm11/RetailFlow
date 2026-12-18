# Integration events

The API and expiry worker record order transitions and physical stock adjustments in PostgreSQL. Each event identifies the affected resources and business fact using JSON values. Consumers can read the contract in any language using the envelope and payload fields below.

## Envelope

All fields are required. UUIDs are nonempty JSON strings. Timestamps are UTC ISO 8601 strings ending in `Z`. Fractional seconds may be present.

| JSON field | Type | Meaning |
| --- | --- | --- |
| `eventId` | UUID | Unique ID of the committed event. Reuse it on each delivery attempt and deduplicate by consumer identity and event ID. |
| `eventType` | String | One of the stable names in the payload table. |
| `schemaVersion` | Integer | Payload contract version for this event type. All contracts below use version `1`. |
| `aggregateId` | UUID | `payload.orderId` for order events or `payload.storeId` for physical adjustments. |
| `occurredAt` | UTC timestamp | Business transition time selected using PostgreSQL time. For closure it equals the terminal timestamp in the payload. For an adjustment it equals the movement timestamp. |
| `correlationId` | UUID | Correlates the event with the API request attempt that committed or the expiry work attempt that committed. Equal to `payload.correlationId`. |
| `payload` | JSON object | Fields for the selected `(eventType, schemaVersion)`. |

## Version 1 order payloads

Every payload has `orderId`, `storeId`, and `correlationId` as nonempty UUID strings. For a user action, `actorUserId` is the local application user UUID. The event carries no external identity claims or credentials. Its type identifies the resulting order state.

| Event | `eventType` | Additional required fields | Business fact |
| --- | --- | --- | --- |
| `OrderReserved` | `order.reserved` | `actorUserId`, `expiresAt` | The order and all holds committed. `expiresAt` is the stored reservation deadline and is later than `occurredAt`. |
| `OrderConfirmed` | `order.confirmed` | `actorUserId`, `confirmedAt` | An authorized user confirmed the order and its held stock was consumed. `confirmedAt` equals `occurredAt`. |
| `OrderCancelled` | `order.cancelled` | `actorUserId`, `cancelledAt` | An authorized user cancelled the order and its held stock was released. `cancelledAt` equals `occurredAt`. |
| `OrderExpired` | `order.expired` | `expiredAt` | The expiry worker closed the order and released its held stock. `expiredAt` equals `occurredAt` and is the actual closure time. |

An expiry event omits `actorUserId`. Its type identifies the system action. The payloads contain no order items, internal entity state, or references that require consumers to query the Order database.

## Version 1 inventory payload

`inventory.adjusted` records a committed physical stock change.

| Field | Type | Meaning |
| --- | --- | --- |
| `movementId` | UUID | ID of the committed inventory movement. |
| `storeId` | UUID | Store that owns the balance. |
| `productId` | UUID | Product whose on-hand stock changed. |
| `kind` | String | `receipt` or `correction`. |
| `quantityDelta` | Integer | Signed on-hand stock change. Receipts are positive. |
| `actorUserId` | UUID | Local user who made the adjustment. |
| `correlationId` | UUID | Correlation ID of the committed request. |

### Example

```json
{
  "eventId": "10000000-0000-0000-0000-000000000001",
  "eventType": "order.reserved",
  "schemaVersion": 1,
  "aggregateId": "20000000-0000-0000-0000-000000000002",
  "occurredAt": "2026-12-13T14:05:10Z",
  "correlationId": "50000000-0000-0000-0000-000000000005",
  "payload": {
    "orderId": "20000000-0000-0000-0000-000000000002",
    "storeId": "30000000-0000-0000-0000-000000000003",
    "actorUserId": "40000000-0000-0000-0000-000000000004",
    "correlationId": "50000000-0000-0000-0000-000000000005",
    "expiresAt": "2026-12-13T14:20:10Z"
  }
}
```

## Storage and compatibility

- The outbox stores `eventId`, `eventType`, `schemaVersion`, `aggregateId`, and `occurredAt` in columns. The JSONB `payload` column stores the nested payload object. The transport envelope takes `correlationId` from that object. Delivery metadata such as claim tokens and attempt counts stays in the outbox. [Database schema](database.md#movements-and-messaging)
- The generated JSON serializer writes pinned field names from the versioned payload types. PostgreSQL stages the JSON object inside the business transaction. The order, stock effects, history, and outbox row commit together. A physical adjustment commits its stock change, movement, and outbox row together. The PostgreSQL outbox is the handoff point for delivery.
- A serialization failure aborts the business transaction, including any order-create idempotency claim acquired in that transaction. The API returns a generic failure with its request correlation ID. The expiry worker logs the affected order, continues processing other candidates, and revisits the failed candidate on a later sweep. A repeated successful command produces no new order event. [Order API](api-contract.md#orders)
- Dispatch by the pair `(eventType, schemaVersion)` and validate required fields before applying effects. Readers can ignore unfamiliar optional fields on supported versions. A removed field, changed meaning or type, or newly required field requires a new schema version. Preserve stored events in their original version.
- Legacy `order.created` rows and already-published demo fixture payloads predate these wire contracts. Historical data keeps its original payload. A consumer or dispatcher must handle unsupported types or versions explicitly and avoid inferring missing envelope fields from private domain objects.

The [contract tests](../tests/RetailFlow.UnitTests/OrderIntegrationEventTests.cs) pin the complete order JSON shape. PostgreSQL integration tests verify [order payloads](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.OrderEventHistory.cs), [inventory payloads](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.InventoryAudit.cs), and [rollback after serialization failures](../tests/RetailFlow.IntegrationTests/AccessPolicyTests.OutboxSerialization.cs).

RabbitMQ uses the event type as the routing key. [Exchange, queue, and dead-letter topology](local-rabbitmq.md#event-topology)
