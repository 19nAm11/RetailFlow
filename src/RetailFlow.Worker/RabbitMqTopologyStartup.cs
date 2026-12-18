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
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            attempt.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                await RabbitMqTopology.DeclareAsync(options.Value.ConnectionUri, attempt.Token);
                logger.LogInformation("Verified RabbitMQ topology for {Exchange} and {Queue}",
                    RabbitMqTopology.EventsExchange, RabbitMqTopology.AuditQueue);
                return;
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested &&
                error is RabbitMQClientException or IOException or TimeoutException or OperationCanceledException)
            {
                var replyCode = (error as OperationInterruptedException)?.ShutdownReason?.ReplyCode;
                logger.LogWarning("RabbitMQ topology verification failed with {FailureType} and AMQP reply code {ReplyCode}. Retrying in 15 seconds.",
                    error.GetType().Name, replyCode);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
        }
    }
}
