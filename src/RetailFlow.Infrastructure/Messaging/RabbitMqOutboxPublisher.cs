using RetailFlow.Infrastructure.Observability;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using RetailFlow.Application.Events;
using RetailFlow.Infrastructure.Configuration;

namespace RetailFlow.Infrastructure.Messaging;

public enum OutboxPublishOutcome
{
    Unconfirmed,
    Confirmed,
    Returned,
    Rejected,
    BrokerUnavailable,
    TimedOut
}

public interface IOutboxPublisher
{
    /// <summary>Reports whether the broker positively confirmed the routed message.</summary>
    Task<OutboxPublishOutcome> PublishConfirmedAsync(IntegrationEventEnvelope message, CancellationToken cancellationToken);
}

public sealed class RabbitMqOutboxPublisher(IOptions<MessagingOptions> options) : IOutboxPublisher, IAsyncDisposable
{
    private static readonly TimeSpan ConfirmationTimeout = TimeSpan.FromSeconds(5);
    private IConnection? connection;
    private IChannel? channel;

    public async Task<OutboxPublishOutcome> PublishConfirmedAsync(IntegrationEventEnvelope message, CancellationToken cancellationToken)
    {
        IChannel publishingChannel;
        try
        {
            publishingChannel = channel ?? await OpenChannelAsync(cancellationToken);
        }
        catch (Exception error) when (IsTransportFailure(error))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return OutboxPublishOutcome.BrokerUnavailable;
        }

        var properties = new BasicProperties
        {
            Headers = OperationalTracing.Headers(System.Diagnostics.Activity.Current),
            MessageId = message.EventId.ToString("D"),
            CorrelationId = message.CorrelationId.ToString("D"),
            Type = message.EventType,
            ContentType = "application/json",
            Persistent = true
        };
        var body = JsonSerializer.SerializeToUtf8Bytes(message, IntegrationEventJsonContext.Default.IntegrationEventEnvelope);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ConfirmationTimeout);
        try
        {
            // In RabbitMQ.Client 7.3, with both publisher confirmation flags enabled, this await includes
            // the matching broker ACK. A NACK or a mandatory return faults the tracked publish.
            await publishingChannel.BasicPublishAsync(RabbitMqTopology.EventsExchange, message.EventType, mandatory: true,
                properties, body, deadline.Token);
            return OutboxPublishOutcome.Confirmed;
        }
        catch (PublishException error)
        {
            return error.IsReturn ? OutboxPublishOutcome.Returned : OutboxPublishOutcome.Rejected;
        }
        catch (Exception error) when (IsTransportFailure(error))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The broker may have received the message even though no confirmation reached this connection.
            return error is TimeoutException || deadline.IsCancellationRequested
                ? OutboxPublishOutcome.TimedOut
                : OutboxPublishOutcome.Unconfirmed;
        }
    }

    private async Task<IChannel> OpenChannelAsync(CancellationToken cancellationToken)
    {
        var factory = new ConnectionFactory
        {
            Uri = new Uri(options.Value.ConnectionUri),
            ClientProvidedName = "retailflow-outbox",
            AutomaticRecoveryEnabled = false,
            RequestedConnectionTimeout = TimeSpan.FromSeconds(5),
            ContinuationTimeout = TimeSpan.FromSeconds(5)
        };
        connection = await factory.CreateConnectionAsync(cancellationToken);
        channel = await connection.CreateChannelAsync(new CreateChannelOptions(
            publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), cancellationToken);
        await RabbitMqTopology.VerifyAsync(channel, cancellationToken);
        return channel;
    }

    private static bool IsTransportFailure(Exception error) =>
        error is RabbitMQClientException or IOException or SocketException or AuthenticationException or TimeoutException or OperationCanceledException;

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (channel is not null)
            {
                await channel.DisposeAsync();
            }
        }
        finally
        {
            if (connection is not null)
            {
                await connection.DisposeAsync();
            }
        }
    }
}
