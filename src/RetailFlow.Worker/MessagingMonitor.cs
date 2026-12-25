using RetailFlow.Infrastructure.Observability;
using System.Data.Common;
using System.Net.Sockets;
using System.Security.Authentication;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Messaging;
using RetailFlow.Infrastructure.Persistence;

namespace RetailFlow.Worker;

public sealed class MessagingMonitor(IServiceScopeFactory scopes, IOptions<MessagingOptions> options, MessagingMetrics metrics,
    ILogger<MessagingMonitor> logger) : BackgroundService
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);
    private bool _outboxUnavailable;
    private bool _rabbitUnavailable;
    private bool _backlogged;
    private bool _quarantined;
    private bool _auditDeadLetters;
    private bool _analyticsDeadLetters;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        try
        {
            do
            {
                using var operationScope = logger.BeginScope(new LogCorrelation(Guid.NewGuid(), Operation: LogOperation.SampleMessaging));
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    await Task.WhenAll(SampleOutboxAsync(stoppingToken), SampleDeadLettersAsync(stoppingToken));
                }
                finally
                {
                    metrics.RecordJob("messaging.sample", started);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task SampleOutboxAsync(CancellationToken stoppingToken)
    {
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        probe.CancelAfter(ProbeTimeout);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var snapshot = await scope.ServiceProvider.GetRequiredService<PostgresOutboxDispatch>().ReadBacklogAsync(probe.Token);
            metrics.Outbox = snapshot;
            ReportSampleAvailable("postgres", ref _outboxUnavailable);
            logger.LogDebug((int)LogCode.OutboxSample, "Outbox sample has {UnpublishedCount} unpublished, {QuarantinedCount} quarantined, oldest unpublished {OldestUnpublishedSeconds}s, oldest pending {OldestPendingSeconds}s",
                snapshot.Unpublished, snapshot.Quarantined, snapshot.OldestUnpublishedSeconds, snapshot.OldestPendingSeconds);

            var backlogged = MessagingMetrics.IsBacklogged(snapshot);
            if (_backlogged != backlogged)
            {
                logger.Log(backlogged ? LogLevel.Warning : LogLevel.Information, (int)LogCode.BacklogChanged,
                    "Outbox backlog indicator changed to {BacklogActive}. Unpublished {UnpublishedCount}, quarantined {QuarantinedCount}, oldest unpublished {OldestUnpublishedSeconds}s, oldest pending {OldestPendingSeconds}s",
                    backlogged, snapshot.Unpublished, snapshot.Quarantined, snapshot.OldestUnpublishedSeconds, snapshot.OldestPendingSeconds);
                _backlogged = backlogged;
            }

            var hasQuarantine = snapshot.Quarantined > 0;
            if (_quarantined != hasQuarantine)
            {
                logger.Log(hasQuarantine ? LogLevel.Warning : LogLevel.Information, (int)LogCode.QuarantineChanged, "Outbox quarantine count is {QuarantinedCount}", snapshot.Quarantined);
                _quarantined = hasQuarantine;
            }
        }
        catch (Exception error) when (error is DbException or RetryLimitExceededException or TimeoutException or OperationCanceledException)
        {
            stoppingToken.ThrowIfCancellationRequested();
            metrics.Outbox = null;
            ReportSampleUnavailable("postgres", error, ref _outboxUnavailable);
        }
    }

    private async Task SampleDeadLettersAsync(CancellationToken stoppingToken)
    {
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        probe.CancelAfter(ProbeTimeout);
        try
        {
            var factory = new ConnectionFactory
            {
                Uri = new Uri(options.Value.ConnectionUri),
                ClientProvidedName = "retailflow-messaging-monitor",
                AutomaticRecoveryEnabled = false,
                RequestedConnectionTimeout = ProbeTimeout,
                ContinuationTimeout = ProbeTimeout
            };
            await using var connection = await factory.CreateConnectionAsync(probe.Token);
            await using var channel = await connection.CreateChannelAsync(cancellationToken: probe.Token);
            var audit = await channel.QueueDeclarePassiveAsync(RabbitMqTopology.AuditDeadLetterQueue, probe.Token);
            var analytics = await channel.QueueDeclarePassiveAsync(RabbitMqTopology.OrderAnalyticsDeadLetterQueue, probe.Token);
            metrics.DeadLetters = new(audit.MessageCount, analytics.MessageCount);
            ReportSampleAvailable("rabbitmq", ref _rabbitUnavailable);
            ReportDeadLetters(RabbitMqTopology.AuditDeadLetterQueue, audit.MessageCount, ref _auditDeadLetters);
            ReportDeadLetters(RabbitMqTopology.OrderAnalyticsDeadLetterQueue, analytics.MessageCount, ref _analyticsDeadLetters);
        }
        catch (Exception error) when (error is RabbitMQClientException or IOException or SocketException or AuthenticationException or
                                     TimeoutException or OperationCanceledException)
        {
            stoppingToken.ThrowIfCancellationRequested();
            metrics.DeadLetters = null;
            ReportSampleUnavailable("rabbitmq", error, ref _rabbitUnavailable);
        }
    }

    private void ReportDeadLetters(string queue, uint count, ref bool hadMessages)
    {
        logger.LogDebug((int)LogCode.DeadLetterSample, "Dead-letter sample for {Queue} has {DeadLetterReadyCount} ready messages", queue, count);
        var hasMessages = count > 0;
        if (hadMessages != hasMessages)
        {
            logger.Log(hasMessages ? LogLevel.Warning : LogLevel.Information, (int)LogCode.DeadLetterCountChanged, "Dead-letter queue {Queue} has {DeadLetterReadyCount} ready messages", queue, count);
            hadMessages = hasMessages;
        }
    }

    private void ReportSampleAvailable(string source, ref bool wasUnavailable)
    {
        if (wasUnavailable)
        {
            logger.LogInformation((int)LogCode.SampleRecovered, "Messaging metrics sample recovered for {Source}", source);
            wasUnavailable = false;
        }
    }

    private void ReportSampleUnavailable(string source, Exception error, ref bool wasUnavailable)
    {
        if (!wasUnavailable)
        {
            logger.LogWarning((int)LogCode.SampleFailed, "Messaging metrics sample unavailable for {Source}. Failure type {FailureType}", source, OperationalLogging.Classify(error));
            wasUnavailable = true;
        }
    }
}
