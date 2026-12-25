using RetailFlow.Infrastructure.Observability;
using System.Text.Json;
using RetailFlow.Application.Events;
using RetailFlow.Application.Inventory;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Inventory;
using RetailFlow.Infrastructure.Persistence.Entities;

namespace RetailFlow.Infrastructure.Persistence;

internal static class PostgresOutbox
{
    public static void StageOrder(RetailFlowDbContext db, OrderIntegrationEvent message, Guid storeId) =>
        Stage(db, message.EventId, message.AggregateId, storeId, message.AggregateId, message.EventType,
            message.SchemaVersion, message.OccurredAt, message.Payload);

    public static void StageAdjustment(RetailFlowDbContext db, InventoryMovement movement, IntegrationEventJsonContext json)
    {
        var kind = movement.Kind switch
        {
            InventoryMovementKind.Receipt => "receipt",
            InventoryMovementKind.Correction => "correction",
            _ => throw new ArgumentOutOfRangeException(nameof(movement), "Expected a physical stock adjustment.")
        };
        var payload = new InventoryAdjusted(movement.Id, movement.StoreId, movement.ProductId, kind,
            movement.OnHandDelta, movement.ActorUserId!.Value, movement.CorrelationId);
        Stage(db, movement.EventId!.Value, movement.StoreId, movement.StoreId, null, InventoryAdjusted.EventType,
            InventoryAdjusted.SchemaVersion, movement.OccurredAtUtc, IntegrationEventJsonContext.SerializePayload(payload, json.InventoryAdjusted));
    }

    private static void Stage(RetailFlowDbContext db, Guid eventId, Guid aggregateId, Guid storeId, Guid? orderId,
        string eventType, int schemaVersion, DateTime occurredAtUtc, JsonElement payload)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("An outbox event must be staged in the business transaction.");
        }

        db.OutboxEvents.Add(new OutboxEvent
        {
            EventId = eventId,
            AggregateId = aggregateId,
            StoreId = storeId,
            OrderId = orderId,
            EventType = eventType,
            SchemaVersion = schemaVersion,
            TraceParent = OperationalTracing.TraceParent(System.Diagnostics.Activity.Current),
            Payload = payload.GetRawText(),
            CreatedAtUtc = occurredAtUtc,
            DispatchAfterAtUtc = occurredAtUtc
        });
    }
}
