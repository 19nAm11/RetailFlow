using RetailFlow.Application.Orders;
using RetailFlow.Domain.Orders;

namespace RetailFlow.Infrastructure.Persistence.Entities;

public sealed class OrderEvent
{
    private OrderEvent()
    {
    }

    public Guid OrderId { get; private init; }
    public short Sequence { get; private init; }
    public string EventType { get; private init; } = null!;
    public DateTime OccurredAtUtc { get; private init; }
    public Guid? ActorUserId { get; private init; }
    public string? ProcessName { get; private init; }
    public Guid? CorrelationId { get; private init; }

    internal static OrderEvent Record(Order order, Guid correlationId, string? processName = null) => new()
    {
        OrderId = order.Id,
        Sequence = order.Status == OrderStatus.Reserved ? (short)1 : (short)2,
        EventType = order.Status switch
        {
            OrderStatus.Reserved => OrderReserved.EventType,
            OrderStatus.Confirmed => OrderConfirmed.EventType,
            OrderStatus.Cancelled => OrderCancelled.EventType,
            OrderStatus.Expired => OrderExpired.EventType,
            _ => throw new ArgumentOutOfRangeException(nameof(order))
        },
        OccurredAtUtc = order.UpdatedAtUtc,
        ActorUserId = order.Status == OrderStatus.Reserved ? order.CreatedByUserId : order.ClosedByUserId,
        ProcessName = processName,
        CorrelationId = correlationId
    };
}
