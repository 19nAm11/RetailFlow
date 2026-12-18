namespace RetailFlow.Application.Orders;

public sealed record OrderEventHistory(Guid OrderId, OrderEventDetails[] Events);

public sealed record OrderEventDetails(short Sequence, string EventType, DateTime OccurredAt, OrderEventActor Actor, Guid? CorrelationId);

public sealed record OrderEventActor(string Kind, Guid? UserId, string? ProcessName);
