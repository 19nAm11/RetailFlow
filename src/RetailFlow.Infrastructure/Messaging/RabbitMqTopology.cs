using RabbitMQ.Client;
using RetailFlow.Application.Inventory;
using RetailFlow.Application.Orders;

namespace RetailFlow.Infrastructure.Messaging;

public static class RabbitMqTopology
{
    public const string EventsExchange = "retailflow.events";
    public const string DeadLetterExchange = "retailflow.events.dlx";
    public const string AuditReplayExchange = "retailflow.replay.audit";
    public const string AnalyticsReplayExchange = "retailflow.replay.analytics";
    public const string AuditQueue = "retailflow.audit.events";
    public const string AuditDeadLetterQueue = "retailflow.audit.events.dead-letter";
    public const string AuditDeadLetterRoutingKey = AuditDeadLetterQueue;
    public const string OrderAnalyticsQueue = "retailflow.analytics.orders";
    public const string OrderAnalyticsDeadLetterQueue = "retailflow.analytics.orders.dead-letter";

    private static readonly string[] OrderRoutingKeys =
    [
        OrderReserved.EventType, OrderConfirmed.EventType, OrderCancelled.EventType, OrderExpired.EventType
    ];

    /// <summary>Declares and verifies the RetailFlow topology using acknowledged AMQP operations.</summary>
    public static async Task DeclareAsync(string connectionUri, CancellationToken cancellationToken)
        => await WithChannelAsync(connectionUri, DeclareAsync, cancellationToken);

    public static async Task VerifyAsync(string connectionUri, CancellationToken cancellationToken)
        => await WithChannelAsync(connectionUri, VerifyAsync, cancellationToken);

    private static async Task WithChannelAsync(string connectionUri,
        Func<IChannel, CancellationToken, Task> operation, CancellationToken cancellationToken)
    {
        var factory = new ConnectionFactory
        {
            Uri = new Uri(connectionUri),
            ClientProvidedName = "retailflow-topology",
            AutomaticRecoveryEnabled = false,
            RequestedConnectionTimeout = TimeSpan.FromSeconds(5),
            ContinuationTimeout = TimeSpan.FromSeconds(5)
        };
        await using var connection = await factory.CreateConnectionAsync(cancellationToken);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
        await operation(channel, cancellationToken);
    }

    // Passive checks require access to the existing resources, without permission to change topology.
    public static async Task VerifyAsync(IChannel channel, CancellationToken cancellationToken)
    {
        await channel.ExchangeDeclarePassiveAsync(EventsExchange, cancellationToken);
        foreach (var queue in new[] { AuditQueue, AuditDeadLetterQueue, OrderAnalyticsQueue, OrderAnalyticsDeadLetterQueue })
        {
            await channel.QueueDeclarePassiveAsync(queue, cancellationToken);
        }
    }

    public static async Task DeclareAsync(IChannel channel, CancellationToken cancellationToken)
    {
        await channel.ExchangeDeclareAsync(EventsExchange, ExchangeType.Topic, durable: true, autoDelete: false,
            cancellationToken: cancellationToken);
        await channel.ExchangeDeclareAsync(DeadLetterExchange, ExchangeType.Direct, durable: true, autoDelete: false,
            cancellationToken: cancellationToken);

        await DeclareSubscriptionAsync(channel, AuditQueue, AuditDeadLetterQueue, [.. OrderRoutingKeys, InventoryAdjusted.EventType], cancellationToken);
        await DeclareSubscriptionAsync(channel, OrderAnalyticsQueue, OrderAnalyticsDeadLetterQueue, OrderRoutingKeys, cancellationToken);
        await DeclareReplayExchangeAsync(channel, AuditReplayExchange, AuditQueue, [.. OrderRoutingKeys, InventoryAdjusted.EventType], cancellationToken);
        await DeclareReplayExchangeAsync(channel, AnalyticsReplayExchange, OrderAnalyticsQueue, OrderRoutingKeys, cancellationToken);
    }

    private static async Task DeclareReplayExchangeAsync(IChannel channel, string exchange, string queue, string[] routingKeys,
        CancellationToken cancellationToken)
    {
        await channel.ExchangeDeclareAsync(exchange, ExchangeType.Direct, durable: true, autoDelete: false, cancellationToken: cancellationToken);
        foreach (var routingKey in routingKeys)
        {
            await channel.QueueBindAsync(queue, exchange, routingKey, cancellationToken: cancellationToken);
        }
    }

    private static async Task DeclareSubscriptionAsync(IChannel channel, string queue, string deadLetterQueue, string[] routingKeys,
        CancellationToken cancellationToken)
    {
        // Declare the dead-letter target before the source can send anything to it.
        await channel.QueueDeclareAsync(deadLetterQueue, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?> { ["x-queue-type"] = "quorum" }, cancellationToken: cancellationToken);
        await channel.QueueBindAsync(deadLetterQueue, DeadLetterExchange, deadLetterQueue,
            cancellationToken: cancellationToken);

        await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?>
            {
                ["x-queue-type"] = "quorum",
                ["x-dead-letter-exchange"] = DeadLetterExchange,
                ["x-dead-letter-routing-key"] = deadLetterQueue,
                ["x-dead-letter-strategy"] = "at-least-once",
                ["x-overflow"] = "reject-publish"
            }, cancellationToken: cancellationToken);
        foreach (var routingKey in routingKeys)
        {
            await channel.QueueBindAsync(queue, EventsExchange, routingKey, cancellationToken: cancellationToken);
        }
    }
}
