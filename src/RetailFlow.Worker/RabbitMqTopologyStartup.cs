using RetailFlow.Infrastructure.Observability;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client.Exceptions;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Messaging;

namespace RetailFlow.Worker;

public sealed class RabbitMqTopologyStartup(IOptions<MessagingOptions> options, ILogger<RabbitMqTopologyStartup> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            using var operationScope = logger.BeginScope(new LogCorrelation(Guid.NewGuid(), Operation: LogOperation.VerifyTopology));
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            attempt.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                await RabbitMqTopology.VerifyAsync(options.Value.ConnectionUri, attempt.Token);
                logger.LogInformation((int)LogCode.TopologyVerified, "Verified RabbitMQ topology for {Exchange} and {Queue}",
                    RabbitMqTopology.EventsExchange, RabbitMqTopology.AuditQueue);
                return;
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested &&
                error is RabbitMQClientException or IOException or TimeoutException or OperationCanceledException)
            {
                var replyCode = (error as OperationInterruptedException)?.ShutdownReason?.ReplyCode;
                logger.LogWarning((int)LogCode.TopologyFailed, "RabbitMQ topology verification failed with {FailureType} and AMQP reply code {ReplyCode}. Retrying in 15 seconds.",
                    OperationalLogging.Classify(error), replyCode);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
        }
    }
}
