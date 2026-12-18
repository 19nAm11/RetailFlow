using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Application.Events;
using RetailFlow.Domain.Orders;

namespace RetailFlow.Infrastructure.Persistence;

public static class PostgresOrderAnalytics
{
    public static async Task<bool> TryApplyAsync(RetailFlowDbContext db, IntegrationEventEnvelope message, OrderStatus status,
        CancellationToken cancellationToken)
    {
        // Version 1 events omit prices. Use the immutable order total and verify the delivered event against its outbox row.
        var source = await (from stored in db.OutboxEvents.AsNoTracking()
                            join order in db.Orders.AsNoTracking().IgnoreAutoIncludes()
                                on new { Id = stored.OrderId, stored.StoreId } equals new { Id = (Guid?)order.Id, order.StoreId }
                            where stored.EventId == message.EventId && stored.OrderId == message.AggregateId &&
                                stored.AggregateId == message.AggregateId && stored.EventType == message.EventType &&
                                stored.SchemaVersion == message.SchemaVersion && stored.CreatedAtUtc == message.OccurredAt
                            select new { stored.Payload, order.StoreId, order.Status, order.CreatedAtUtc, order.ClosedAtUtc, order.TotalAmount })
            .SingleOrDefaultAsync(cancellationToken);
        if (source is null)
        {
            return false;
        }

        // A valid reservation can arrive after its order has already closed.
        var matchesTransition = status == OrderStatus.Reserved
            ? source.CreatedAtUtc == message.OccurredAt
            : source.Status == status && source.ClosedAtUtc == message.OccurredAt;
        if (!matchesTransition)
        {
            return false;
        }

        using var payload = JsonDocument.Parse(source.Payload);
        if (!JsonElement.DeepEquals(payload.RootElement, message.Payload) ||
            !payload.RootElement.TryGetProperty("correlationId", out var correlation) ||
            correlation.ValueKind != JsonValueKind.String || !correlation.TryGetGuid(out var id) || id != message.CorrelationId)
        {
            return false;
        }

        var salesAmount = status == OrderStatus.Confirmed ? source.TotalAmount : 0m;
        var statusName = status.ToString().ToLowerInvariant();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO retailflow.order_analytics AS projection
                (order_id, store_id, status, created_at, state_changed_at, completed_sales_amount, last_event_id)
            VALUES ({message.AggregateId}, {source.StoreId}, {statusName}, {source.CreatedAtUtc}, {message.OccurredAt}, {salesAmount}, {message.EventId})
            ON CONFLICT (order_id, store_id) DO UPDATE SET status = EXCLUDED.status, state_changed_at = EXCLUDED.state_changed_at,
                completed_sales_amount = EXCLUDED.completed_sales_amount, last_event_id = EXCLUDED.last_event_id
            WHERE projection.status = 'reserved' AND EXCLUDED.status <> 'reserved';
            """, cancellationToken);
        return true;
    }
}
