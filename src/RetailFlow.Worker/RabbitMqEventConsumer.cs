using RetailFlow.Infrastructure.Observability;
using System.Net.Sockets;
using System.Security.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Messaging;

namespace RetailFlow.Worker;

public abstract class RabbitMqEventConsumer<THandler>(IOptions<MessagingOptions> options, IServiceProviderIsService services,
    IServiceScopeFactory scopes, MessagingMetrics metrics, ILogger logger, string queue, string connectionName) : BackgroundService
    where THandler : class, IEventDeliveryHandler
{
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(2);
    private readonly SemaphoreSlim handlerSlot = new(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!services.IsService(typeof(THandler)))
        {
            logger.LogInformation((int)LogCode.ConsumerIdle, "Consumption is idle for {Queue} until an event handler is registered", queue);
            return;
        }

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                using var operationScope = logger.BeginScope(new LogCorrelation(Guid.NewGuid(), Operation: LogOperation.ConsumerSession));
                try
                {
                    await ConsumeSessionAsync(stoppingToken);
                }
                catch (Exception error) when (IsSessionFailure(error))
                {
                    stoppingToken.ThrowIfCancellationRequested();
                    metrics.ConsumerFailed(queue, "session_failure");
                    logger.LogWarning((int)LogCode.ConsumerConnectionFailed, "Consumer connection for {Queue} failed with {FailureType}", queue, OperationalLogging.Classify(error));
                }

                if (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogInformation((int)LogCode.ConsumerReconnecting, "Reconnecting the consumer for {Queue} in {Seconds} seconds", queue, ReconnectDelay.TotalSeconds);
                    await Task.Delay(ReconnectDelay, stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task ConsumeSessionAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        var factory = new ConnectionFactory
        {
            Uri = new Uri(settings.ConnectionUri),
            ClientProvidedName = connectionName,
            AutomaticRecoveryEnabled = false,
            ConsumerDispatchConcurrency = 1,
            RequestedConnectionTimeout = TimeSpan.FromSeconds(5),
            ContinuationTimeout = TimeSpan.FromSeconds(5)
        };
        var disconnected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        await using var connection = await factory.CreateConnectionAsync(stoppingToken);
        connection.ConnectionShutdownAsync += (_, _) => SignalDisconnectAsync();
        await using var channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);
        await channel.QueueDeclarePassiveAsync(queue, stoppingToken);
        await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: (ushort)settings.ConsumerPrefetch, global: false, stoppingToken);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.UnregisteredAsync += (_, _) => SignalDisconnectAsync();
        consumer.ShutdownAsync += (_, _) => SignalDisconnectAsync();
        consumer.ReceivedAsync += async (_, args) =>
        {
            var properties = args.BasicProperties;
            using var processing = OperationalTracing.Consume(properties.Headers, queue);
            processing?.SetStatus(System.Diagnostics.ActivityStatusCode.Error);
            var messageId = Guid.TryParse(properties.MessageId, out var parsed) ? parsed : (Guid?)null;
            var correlation = Guid.TryParse(properties.CorrelationId, out var id) && id != Guid.Empty ? id : Guid.NewGuid();
            using var eventScope = logger.BeginScope(new LogCorrelation(correlation, messageId, Operation: LogOperation.ConsumeEvent));
            try
            {
                await SettleDeliveryAsync(channel, args, processing, session.Token);
            }
            catch (OperationCanceledException) when (session.IsCancellationRequested)
            {
                // Closing the channel returns unsettled deliveries to RabbitMQ.
            }
            catch (Exception error) when (IsSessionFailure(error))
            {
                logger.LogWarning((int)LogCode.SettlementFailed, "Consumer settlement for {Queue} failed with {FailureType}", queue, OperationalLogging.Classify(error));
                disconnected.TrySetResult("settlement_failure");
            }
        };

        string? consumerTag = null;
        try
        {
            consumerTag = await channel.BasicConsumeAsync(queue, autoAck: false, consumer, stoppingToken);
            logger.LogInformation((int)LogCode.ConsumerStarted, "Consuming events from {Queue} with prefetch {Prefetch}", queue, settings.ConsumerPrefetch);
            var reason = await disconnected.Task.WaitAsync(stoppingToken);
            stoppingToken.ThrowIfCancellationRequested();
            metrics.ConsumerFailed(queue, reason);
            logger.LogWarning((int)LogCode.SessionEnded, "Consumer session ended for {Queue} with reason {Reason}", queue, reason);
        }
        finally
        {
            await session.CancelAsync();
            if (consumerTag is not null && channel.IsOpen && !disconnected.Task.IsCompleted)
            {
                // Cancel outside the delivery callback so the channel can drain its callback dispatcher.
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    await channel.BasicCancelAsync(consumerTag, cancellationToken: timeout.Token);
                }
                catch (Exception error) when (IsSessionFailure(error))
                {
                    logger.LogDebug((int)LogCode.SubscriptionCancellationFailed, "Subscription cancellation for {Queue} ended with {FailureType}", queue, OperationalLogging.Classify(error));
                }
            }
        }

        Task SignalDisconnectAsync()
        {
            disconnected.TrySetResult("session_disconnected");
            return Task.CompletedTask;
        }
    }

    private async Task SettleDeliveryAsync(IChannel channel, BasicDeliverEventArgs args, System.Diagnostics.Activity? processing, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var delivery = new AuditDelivery(args.RoutingKey, args.BasicProperties.MessageId, args.BasicProperties.CorrelationId,
            args.BasicProperties.ContentType, args.Redelivered, args.Body.ToArray());
        var eventId = Guid.TryParse(delivery.MessageId, out var parsedId) ? parsedId : (Guid?)null;
        var correlationId = Guid.TryParse(delivery.CorrelationId, out var parsedCorrelation) ? parsedCorrelation : (Guid?)null;
        var outcome = await HandleAsync(delivery, cancellationToken).WaitAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (outcome == AuditDeliveryOutcome.Acknowledge)
        {
            await channel.BasicAckAsync(args.DeliveryTag, multiple: false, cancellationToken);
            processing?.SetStatus(System.Diagnostics.ActivityStatusCode.Ok);
            logger.LogInformation((int)LogCode.AcknowledgementSent,
                "Sent acknowledgement for event {EventId} with correlation {CorrelationId} on {Queue}. Redelivery {Redelivered}",
                eventId, correlationId, queue, delivery.Redelivered);
            return;
        }

        var delay = outcome == AuditDeliveryOutcome.Retry
            ? EventRetryPolicy.GetDelay(args.Redelivered, args.BasicProperties.Headers)
            : null;
        var reason = delay.HasValue ? "transient" : outcome == AuditDeliveryOutcome.Retry ? "retry_budget_unavailable" : "permanent_failure";
        metrics.ConsumerFailed(queue, reason);
        if (delay is { } backoff)
        {
            logger.LogInformation((int)LogCode.DeliveryRequeued, "Event {EventId} with correlation {CorrelationId} on {Queue} will be requeued after {RetryDelaySeconds}s. Redelivery {Redelivered}",
                eventId, correlationId, queue, backoff.TotalSeconds, delivery.Redelivered);
            await Task.Delay(backoff, cancellationToken);
        }

        // BasicReject counts a failed delivery toward the quorum queue's delivery limit in RabbitMQ 4.4.
        await channel.BasicRejectAsync(args.DeliveryTag, requeue: delay.HasValue, cancellationToken);
        if (delay.HasValue)
        {
            metrics.ConsumerRetried(queue);
        }
        else
        {
            logger.LogWarning((int)LogCode.DeliveryRejected, "Rejected event {EventId} with correlation {CorrelationId} on {Queue} for dead lettering. Reason {Reason}. Redelivery {Redelivered}",
                eventId, correlationId, queue, reason, delivery.Redelivered);
        }
    }

    private async Task<AuditDeliveryOutcome> HandleAsync(AuditDelivery delivery, CancellationToken cancellationToken)
    {
        // A cancelled callback can exit even if a handler is still unwinding. Keep its scope and slot
        // until it completes so a reconnect never starts a second handler alongside it.
        await handlerSlot.WaitAsync(cancellationToken);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var handler = scope.ServiceProvider.GetRequiredService<THandler>();
            return await handler.HandleAsync(delivery, cancellationToken);
        }
        catch (Exception error)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var retryable = EventRetryPolicy.IsTransient(error);
            var eventId = Guid.TryParse(delivery.MessageId, out var parsedId) ? parsedId : (Guid?)null;
            var correlationId = Guid.TryParse(delivery.CorrelationId, out var parsedCorrelation) ? parsedCorrelation : (Guid?)null;
            logger.LogWarning((int)LogCode.HandlerFailed, "Event {EventId} with correlation {CorrelationId} on {Queue} failed with {FailureType}. Retryable {Retryable}",
                eventId, correlationId, queue, OperationalLogging.Classify(error), retryable);
            return retryable ? AuditDeliveryOutcome.Retry : AuditDeliveryOutcome.Reject;
        }
        finally
        {
            handlerSlot.Release();
        }
    }

    private static bool IsSessionFailure(Exception error) =>
        error is RabbitMQClientException or IOException or SocketException or AuthenticationException or TimeoutException or OperationCanceledException;
}
