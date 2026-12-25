using RetailFlow.Infrastructure.Observability;
using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client.Exceptions;
using RetailFlow.Application.Events;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Messaging;
using RetailFlow.Infrastructure.Persistence;

namespace RetailFlow.Worker;

public sealed class OutboxWorker(IServiceScopeFactory scopes, IOptions<OperationalOptions> options, MessagingMetrics metrics,
    ILogger<OutboxWorker> logger)
    : BackgroundService
{
    private static readonly TimeSpan ClaimLease = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan PublishBudget = TimeSpan.FromSeconds(20);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        var interval = TimeSpan.FromSeconds(settings.OutboxPollIntervalSeconds);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                using var batch = OperationalTracing.StartJob("outbox.dispatch");
                using var operationScope = logger.BeginScope(new LogCorrelation(Guid.NewGuid(), Operation: LogOperation.DispatchOutbox));
                try
                {
                    await DispatchBatchAsync(settings, interval, stoppingToken);
                }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested &&
                    error is DbException or RetryLimitExceededException or RabbitMQClientException or IOException or TimeoutException)
                {
                    metrics.PublishFailed("dispatch_interrupted");
                    logger.LogWarning((int)LogCode.DispatchInterrupted, "Outbox batch interrupted by {FailureType}. Remaining claims can be recovered after their lease expires.",
                        OperationalLogging.Classify(error));
                }
                finally
                {
                    metrics.RecordJob("outbox.dispatch", started);
                }

                await Task.Delay(interval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Unsettled deliveries remain eligible when their lease expires.
        }
    }

    private async Task DispatchBatchAsync(OperationalOptions settings, TimeSpan interval, CancellationToken stoppingToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var outbox = scope.ServiceProvider.GetRequiredService<PostgresOutboxDispatch>();
        var claimToken = Guid.NewGuid();
        var claimed = await outbox.ClaimAsync(claimToken, settings.OutboxBatchSize, settings.OutboxMaxAttempts, ClaimLease, stoppingToken);
        if (claimed.Count == 0)
        {
            return;
        }

        foreach (var exhausted in claimed.Where(row => row.Quarantined))
        {
            metrics.PublishFailed("retry_budget_exhausted");
            logger.LogError((int)LogCode.RetryBudgetExhausted, "Outbox event {EventId} of type {EventType} exhausted its retry budget after {AttemptCount} claims.",
                exhausted.EventId, OperationalLogging.EventType(exhausted.EventType), exhausted.AttemptCount);
        }

        var batch = claimed.Where(row => !row.Quarantined).ToArray();
        var publisher = scope.ServiceProvider.GetRequiredService<IOutboxPublisher>();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        budget.CancelAfter(PublishBudget);
        for (var index = 0; index < batch.Length; index++)
        {
            stoppingToken.ThrowIfCancellationRequested();
            if (budget.IsCancellationRequested)
            {
                await ReleaseRemainderAsync(index);
                return;
            }

            var delivery = batch[index];
            using var publish = OperationalTracing.Publish(delivery.TraceParent, delivery.EventType);
            publish?.SetStatus(System.Diagnostics.ActivityStatusCode.Error);
            var message = ReadEnvelope(delivery);
            using var eventScope = logger.BeginScope(new LogCorrelation(message?.CorrelationId ?? Guid.NewGuid(),
                delivery.EventId, Operation: LogOperation.DispatchOutbox));
            if (message is null)
            {
                await RecordFailureAsync(delivery, "invalid_envelope", permanent: true);
                continue;
            }

            if (await outbox.RenewClaimAsync(delivery.EventId, claimToken, ClaimLease, stoppingToken) != 1)
            {
                metrics.PublishFailed("claim_lost");
                logger.LogWarning((int)LogCode.ClaimInactive, "Skipping outbox event {EventId} because its claim is no longer active", delivery.EventId);
                continue;
            }

            if (budget.IsCancellationRequested)
            {
                stoppingToken.ThrowIfCancellationRequested();
                await ReleaseRemainderAsync(index);
                return;
            }

            OutboxPublishOutcome outcome;
            try
            {
                if (delivery.AttemptCount > 1)
                {
                    metrics.PublishRetried();
                    logger.LogInformation((int)LogCode.PublicationRetry, "Retrying publication of outbox event {EventId} with correlation {CorrelationId} on attempt {AttemptCount}",
                        delivery.EventId, message.CorrelationId, delivery.AttemptCount);
                }

                outcome = await publisher.PublishConfirmedAsync(message, budget.Token);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested && budget.IsCancellationRequested)
            {
                outcome = OutboxPublishOutcome.TimedOut;
            }

            stoppingToken.ThrowIfCancellationRequested();
            if (outcome != OutboxPublishOutcome.Confirmed)
            {
                var errorCode = outcome switch
                {
                    OutboxPublishOutcome.Returned => "unroutable",
                    OutboxPublishOutcome.Rejected => "broker_nack",
                    OutboxPublishOutcome.BrokerUnavailable => "broker_unavailable",
                    OutboxPublishOutcome.TimedOut => "publish_timeout",
                    _ => "publish_unconfirmed"
                };
                await RecordFailureAsync(delivery, errorCode, correlationId: message.CorrelationId);
                if (outcome is OutboxPublishOutcome.Returned or OutboxPublishOutcome.Rejected)
                {
                    continue;
                }

                await ReleaseRemainderAsync(index + 1);
                return;
            }

            publish?.SetStatus(System.Diagnostics.ActivityStatusCode.Ok);
            if (await outbox.MarkPublishedAsync(delivery.EventId, claimToken, stoppingToken) == 1)
            {
                metrics.Published();
                logger.LogInformation((int)LogCode.Published, "Published outbox event {EventId} of type {EventType} with correlation {CorrelationId} on attempt {AttemptCount}",
                    delivery.EventId, OperationalLogging.EventType(delivery.EventType), message.CorrelationId, delivery.AttemptCount);
            }
            else
            {
                metrics.PublishFailed("claim_lost");
                logger.LogWarning((int)LogCode.ClaimLost, "Confirmation received after losing the outbox claim for event {EventId} with correlation {CorrelationId} on attempt {AttemptCount}",
                    delivery.EventId, message.CorrelationId, delivery.AttemptCount);
            }
        }

        async Task ReleaseRemainderAsync(int start)
        {
            if (start < batch.Length)
            {
                await outbox.ReleaseUnattemptedAsync(claimToken, batch.Skip(start).Select(row => row.EventId).ToArray(), interval, stoppingToken);
            }
        }

        async Task RecordFailureAsync(OutboxDelivery delivery, string code, bool permanent = false, Guid? correlationId = null)
        {
            metrics.PublishFailed(code);
            var quarantine = permanent || delivery.AttemptCount >= settings.OutboxMaxAttempts;
            var delay = TimeSpan.FromSeconds(Math.Min(60, 1 << Math.Min(delivery.AttemptCount - 1, 6)));
            var settled = await outbox.MarkFailedAsync(delivery.EventId, claimToken, code, quarantine, delay, stoppingToken) == 1;
            logger.Log(quarantine && settled ? LogLevel.Error : LogLevel.Warning, (int)LogCode.DeliveryFailed,
                "Outbox delivery failed for {EventId} of type {EventType} with correlation {CorrelationId} on attempt {AttemptCount}. Code {ErrorCode}. Settled {Settled}. Quarantined {Quarantined}. Retry delay {RetryDelaySeconds}s",
                delivery.EventId, OperationalLogging.EventType(delivery.EventType), correlationId, delivery.AttemptCount, code, settled, quarantine && settled,
                settled && !quarantine ? delay.TotalSeconds : null);
        }
    }

    private static IntegrationEventEnvelope? ReadEnvelope(OutboxDelivery delivery)
    {
        using var json = JsonDocument.Parse(delivery.Payload);
        var payload = json.RootElement;
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("correlationId", out var correlation) ||
            correlation.ValueKind != JsonValueKind.String || !correlation.TryGetGuid(out var correlationId) || correlationId == Guid.Empty)
        {
            return null;
        }

        return new IntegrationEventEnvelope(delivery.EventId, delivery.EventType, delivery.SchemaVersion,
            delivery.AggregateId, delivery.OccurredAtUtc, correlationId, payload.Clone());
    }
}
