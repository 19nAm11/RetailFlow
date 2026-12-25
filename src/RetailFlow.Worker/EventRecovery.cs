using RetailFlow.Infrastructure.Observability;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RetailFlow.Application.Events;
using RetailFlow.Application.Inventory;
using RetailFlow.Application.Orders;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Messaging;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Infrastructure.Persistence.Entities;

namespace RetailFlow.Worker;

public enum EventRecoveryTarget { Outbox, Audit, Analytics }

public sealed record EventRecoveryApproval(string Fingerprint, string Ticket, string Operator, string Approver);

public sealed record EventRecoveryPlan(EventRecoveryTarget Target, Guid EventId, string EventType, int SchemaVersion,
    Guid CorrelationId, string Database, string? Broker, DateTime? QuarantinedAtUtc, int AttemptCount, string? LastErrorCode, string Fingerprint);

public sealed class EventRecoveryException(string code) : Exception(code);

/// <summary>Single-event recovery for the maintenance command on a trusted host.</summary>
public sealed class EventRecovery(RetailFlowDbContext db, IOptions<MessagingOptions> messaging, ILogger<EventRecovery> logger)
{
    private const int MaxBodyBytes = 64 * 1024;

    public async Task<EventRecoveryPlan> InspectAsync(EventRecoveryTarget target, Guid eventId, CancellationToken ct) =>
        (await ReadAsync(target, eventId, ct)).Plan;

    public async Task ApplyAsync(EventRecoveryTarget target, Guid eventId, EventRecoveryApproval approval, CancellationToken ct)
    {
        if (!IsAuditText(approval.Ticket) || !IsAuditText(approval.Operator) || !IsAuditText(approval.Approver) ||
            string.Equals(approval.Operator, approval.Approver, StringComparison.OrdinalIgnoreCase))
        {
            throw new EventRecoveryException("invalid_approval");
        }

        var (plan, message) = await ReadAsync(target, eventId, ct);
        if (!string.Equals(plan.Fingerprint, approval.Fingerprint, StringComparison.OrdinalIgnoreCase))
        {
            throw new EventRecoveryException("approval_fingerprint_mismatch");
        }

        using var scope = logger.BeginScope(new LogCorrelation(plan.CorrelationId, plan.EventId, plan.Target.ToString(), LogOperation.RecoverEvent));
        logger.LogWarning((int)LogCode.RecoveryStarted, "Approved event recovery started");
        try
        {
            if (target == EventRecoveryTarget.Outbox)
            {
                var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE retailflow.outbox_events
                    SET quarantined_at = NULL, attempt_count = 0, last_error_code = NULL,
                        dispatch_after_at = greatest(occurred_at, statement_timestamp())
                    WHERE event_id = {eventId} AND quarantined_at = {plan.QuarantinedAtUtc} AND published_at IS NULL AND claim_token IS NULL
                    """, ct);
                if (changed != 1)
                {
                    throw new EventRecoveryException("outbox_state_changed");
                }

                logger.LogInformation((int)LogCode.OutboxReleased, "Released event to normal outbox dispatch");
                return;
            }

            await ReplayDeadLetterAsync(target, message, ct);
            logger.LogInformation((int)LogCode.ReplayConfirmed, "Replay publish confirmed and source acknowledgement sent");
        }
        catch (Exception error)
        {
            logger.LogWarning((int)LogCode.RecoveryInterrupted, "Event recovery interrupted. Failure {FailureType}",
                OperationalLogging.Classify(error));
            throw;
        }
    }

    private async Task<(EventRecoveryPlan Plan, IntegrationEventEnvelope Message)> ReadAsync(EventRecoveryTarget target, Guid id, CancellationToken ct)
    {
        var row = await db.OutboxEvents.AsNoTracking().SingleOrDefaultAsync(item => item.EventId == id, ct)
            ?? throw new EventRecoveryException("outbox_record_missing");
        if (target == EventRecoveryTarget.Outbox ? row.QuarantinedAtUtc is null || row.PublishedAtUtc is not null || row.ClaimToken is not null
            : row.PublishedAtUtc is null)
        {
            throw new EventRecoveryException("outbox_state_ineligible");
        }

        var message = ReadContract(row);
        if (target == EventRecoveryTarget.Analytics && message.EventType == InventoryAdjusted.EventType)
        {
            throw new EventRecoveryException("event_not_routed_to_target");
        }

        var connection = db.Database.GetDbConnection();
        var database = $"{connection.DataSource}/{connection.Database}";
        var broker = target == EventRecoveryTarget.Outbox ? null : new Uri(messaging.Value.ConnectionUri).GetComponents(
            UriComponents.Scheme | UriComponents.HostAndPort | UriComponents.Path, UriFormat.UriEscaped);
        var envelope = JsonSerializer.SerializeToUtf8Bytes(message, IntegrationEventJsonContext.Default.IntegrationEventEnvelope);
        var binding = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Target = target.ToString(),
            Database = database,
            Broker = broker,
            row.QuarantinedAtUtc,
            EnvelopeSha256 = Convert.ToHexString(SHA256.HashData(envelope))
        });
        var fingerprint = Convert.ToHexString(SHA256.HashData(binding));
        return (new EventRecoveryPlan(target, message.EventId, message.EventType, message.SchemaVersion, message.CorrelationId,
            database, broker, row.QuarantinedAtUtc, row.AttemptCount, OperationalLogging.OutboxError(row.LastErrorCode), fingerprint), message);
    }

    private async Task ReplayDeadLetterAsync(EventRecoveryTarget target, IntegrationEventEnvelope message, CancellationToken ct)
    {
        var (queue, originalQueue, replayExchange) = target switch
        {
            EventRecoveryTarget.Audit => (RabbitMqTopology.AuditDeadLetterQueue, RabbitMqTopology.AuditQueue, RabbitMqTopology.AuditReplayExchange),
            EventRecoveryTarget.Analytics => (RabbitMqTopology.OrderAnalyticsDeadLetterQueue, RabbitMqTopology.OrderAnalyticsQueue, RabbitMqTopology.AnalyticsReplayExchange),
            _ => throw new EventRecoveryException("invalid_target")
        };
        var factory = new ConnectionFactory
        {
            Uri = new Uri(messaging.Value.ConnectionUri),
            ClientProvidedName = "retailflow-event-recovery",
            AutomaticRecoveryEnabled = false,
            RequestedConnectionTimeout = TimeSpan.FromSeconds(5),
            ContinuationTimeout = TimeSpan.FromSeconds(5)
        };
        await using var connection = await factory.CreateConnectionAsync(ct);
        await using var source = await connection.CreateChannelAsync(cancellationToken: ct);
        var delivery = await source.BasicGetAsync(queue, autoAck: false, ct) ?? throw new EventRecoveryException("dead_letter_queue_empty");
        if (!Matches(delivery, queue, originalQueue, replayExchange, message))
        {
            await source.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: true, ct);
            throw new EventRecoveryException("dead_letter_does_not_match_approval");
        }

        await using var publisher = await connection.CreateChannelAsync(new CreateChannelOptions(true, true), ct);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        using var replay = OperationalTracing.Publish(OperationalTracing.ReadHeader(delivery.BasicProperties.Headers), message.EventType);
        replay?.SetTag("messaging.destination.name", replayExchange);
        replay?.SetStatus(System.Diagnostics.ActivityStatusCode.Error);
        await publisher.BasicPublishAsync(replayExchange, message.EventType, mandatory: true,
            new BasicProperties
            {
                Headers = OperationalTracing.Headers(replay),
                MessageId = message.EventId.ToString("D"),
                CorrelationId = message.CorrelationId.ToString("D"),
                Type = message.EventType,
                ContentType = "application/json",
                Persistent = true
            }, delivery.Body, deadline.Token);
        replay?.SetStatus(System.Diagnostics.ActivityStatusCode.Ok);
        // If confirmation or source settlement is uncertain, the original can return. Its original event ID is preserved.
        await source.BasicAckAsync(delivery.DeliveryTag, multiple: false, ct);
    }

    private static bool Matches(BasicGetResult delivery, string deadLetterQueue, string originalQueue, string replayExchange,
        IntegrationEventEnvelope expected)
    {
        var properties = delivery.BasicProperties;
        if (delivery.Body.Length > MaxBodyBytes || delivery.Exchange != RabbitMqTopology.DeadLetterExchange || delivery.RoutingKey != deadLetterQueue ||
            properties.ContentType != "application/json" || properties.Type != expected.EventType ||
            !Guid.TryParse(properties.MessageId, out var messageId) || messageId != expected.EventId ||
            !Guid.TryParse(properties.CorrelationId, out var correlationId) || correlationId != expected.CorrelationId ||
            properties.Headers is null || !properties.Headers.TryGetValue("x-death", out var header) ||
            header is not IList<object?> { Count: > 0 } deaths || deaths[0] is not IDictionary<string, object?> death ||
            ReadHeaderText(FindHeader(death, "queue")) != originalQueue ||
            !IsOriginalRoute(death, replayExchange, expected.EventType))
        {
            return false;
        }

        try
        {
            using var body = JsonDocument.Parse(delivery.Body);
            var actual = body.RootElement.Deserialize(IntegrationEventJsonContext.Default.IntegrationEventEnvelope);
            return HasUniqueFields(body.RootElement) && body.RootElement.EnumerateObject().Count() == 7 && actual?.OccurredAt.Kind == DateTimeKind.Utc &&
                expected == (actual with { Payload = expected.Payload }) && HasUniqueFields(actual.Payload) &&
                JsonElement.DeepEquals(expected.Payload, actual.Payload);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static IntegrationEventEnvelope ReadContract(OutboxEvent row)
    {
        if (row.Payload.Length > MaxBodyBytes || row.SchemaVersion != 1 || row.CreatedAtUtc.Kind != DateTimeKind.Utc)
        {
            throw new EventRecoveryException("unsupported_event_contract");
        }

        using var document = JsonDocument.Parse(row.Payload);
        var payload = document.RootElement;
        if (!HasUniqueFields(payload) || IntegrationEventContract.ReadId(payload, "storeId") != row.StoreId ||
            IntegrationEventContract.ReadId(payload, "correlationId") is not { } correlationId)
        {
            throw new EventRecoveryException("invalid_outbox_payload");
        }

        var fieldCount = row.EventType switch
        {
            InventoryAdjusted.EventType => 7,
            OrderReserved.EventType or OrderConfirmed.EventType or OrderCancelled.EventType => 5,
            OrderExpired.EventType => 4,
            _ => 0
        };
        var hasExpectedOrder = row.EventType == InventoryAdjusted.EventType ? row.OrderId is null : row.OrderId == row.AggregateId;
        var message = new IntegrationEventEnvelope(row.EventId, row.EventType, row.SchemaVersion, row.AggregateId, row.CreatedAtUtc,
            correlationId, payload);
        if (!hasExpectedOrder || payload.EnumerateObject().Count() != fieldCount || !IntegrationEventContract.HasValidPayload(message))
        {
            throw new EventRecoveryException("invalid_outbox_payload");
        }

        return message with { Payload = payload.Clone() };
    }

    private static bool HasUniqueFields(JsonElement payload) => payload.ValueKind == JsonValueKind.Object &&
        payload.EnumerateObject().Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() == payload.EnumerateObject().Count();

    private static string? ReadHeaderText(object? value) => value switch { byte[] bytes => Encoding.UTF8.GetString(bytes), string text => text, _ => null };

    private static object? FindHeader(IDictionary<string, object?> headers, string key) => headers.TryGetValue(key, out var value) ? value : null;

    private static bool IsOriginalRoute(IDictionary<string, object?> death, string replayExchange, string eventType)
    {
        if (FindHeader(death, "routing-keys") is not IList<object?> { Count: 1 } keys)
        {
            return false;
        }

        var exchange = ReadHeaderText(FindHeader(death, "exchange"));
        var route = ReadHeaderText(keys[0]);
        return (exchange == RabbitMqTopology.EventsExchange || exchange == replayExchange) && route == eventType;
    }

    private static bool IsAuditText(string value) => value.Length is > 0 and <= 80 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '@' or '\\');
}
