using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Messaging;
using RetailFlow.Worker;
using Xunit;

namespace RetailFlow.IntegrationTests;

[CollectionDefinition(nameof(RabbitMqTopologyTests), DisableParallelization = true)]
public sealed class RabbitMqTopologyTestCollection;

[Collection(nameof(RabbitMqTopologyTests))]
[Trait("Category", "RabbitMQ")]
public sealed class RabbitMqTopologyTests : IAsyncLifetime
{
    private readonly RabbitMqTestBroker broker = new();

    public Task InitializeAsync() => broker.StartAsync();

    public async Task DisposeAsync() => await broker.DisposeAsync();

    [Fact]
    public async Task RestrictedBrokerAccountsCannotConfigureTopologyOrUseUnrelatedResources()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        var worker = await broker.CreateRestrictedAccountAsync("worker", ct);
        var recovery = await broker.CreateRestrictedAccountAsync("recovery", ct);
        await RabbitMqTopology.VerifyAsync(worker.AbsoluteUri, ct);

        await using var workerConnection = await new ConnectionFactory { Uri = worker }.CreateConnectionAsync(ct);
        await using var recoveryConnection = await new ConnectionFactory { Uri = recovery }.CreateConnectionAsync(ct);

        await Denied(workerConnection, channel => channel.ExchangeDeclareAsync("forbidden.exchange", ExchangeType.Direct, cancellationToken: ct));
        await Denied(workerConnection, channel => channel.QueueDeleteAsync(RabbitMqTopology.AuditQueue, cancellationToken: ct));
        await Denied(workerConnection, channel => channel.QueueBindAsync(RabbitMqTopology.AuditQueue,
            RabbitMqTopology.EventsExchange, "forbidden", cancellationToken: ct));
        await Denied(workerConnection, channel => channel.BasicPublishAsync(RabbitMqTopology.AuditReplayExchange,
            "order.confirmed", mandatory: true, body: "{}"u8.ToArray(), cancellationToken: ct).AsTask());
        await Denied(recoveryConnection, channel => channel.BasicPublishAsync(RabbitMqTopology.EventsExchange,
            "order.confirmed", mandatory: true, body: "{}"u8.ToArray(), cancellationToken: ct).AsTask());
        await Denied(recoveryConnection, channel => channel.BasicGetAsync(RabbitMqTopology.AuditQueue, autoAck: false, ct));
        await Denied(recoveryConnection, channel => channel.QueueDeleteAsync(RabbitMqTopology.AuditDeadLetterQueue, cancellationToken: ct));

        await using var replayChannel = await recoveryConnection.CreateChannelAsync(new CreateChannelOptions(true, true), ct);
        await replayChannel.BasicPublishAsync(RabbitMqTopology.AuditReplayExchange, "order.confirmed",
            mandatory: true, body: "{}"u8.ToArray(), cancellationToken: ct);
        await using var consumer = await workerConnection.CreateChannelAsync(cancellationToken: ct);
        var delivery = await ReadAsync(consumer, RabbitMqTopology.AuditQueue, ct);
        await consumer.BasicRejectAsync(delivery.DeliveryTag, requeue: false, ct);
        var deadLetter = await ReadAsync(replayChannel, RabbitMqTopology.AuditDeadLetterQueue, ct);
        await replayChannel.BasicAckAsync(deadLetter.DeliveryTag, multiple: false, ct);
        var wrongVhost = new UriBuilder(worker) { Path = "/unrelated" }.Uri;
        await Assert.ThrowsAsync<BrokerUnreachableException>(
            () => new ConnectionFactory { Uri = wrongVhost }.CreateConnectionAsync(ct));

        // Removing a required queue must stop verification without recreating resources.
        await using var operatorConnection = await new ConnectionFactory { Uri = broker.ConnectionUri }.CreateConnectionAsync(ct);
        await using var operatorChannel = await operatorConnection.CreateChannelAsync(cancellationToken: ct);
        await operatorChannel.QueueDeleteAsync(RabbitMqTopology.OrderAnalyticsQueue, cancellationToken: ct);
        var missing = await Assert.ThrowsAnyAsync<OperationInterruptedException>(
            () => RabbitMqTopology.VerifyAsync(worker.AbsoluteUri, ct));
        Assert.Equal<ushort?>(404, missing.ShutdownReason?.ReplyCode);

        async Task Denied(IConnection connection, Func<IChannel, Task> operation)
        {
            await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(true, true), ct);
            var error = await Record.ExceptionAsync(() => operation(channel));
            Assert.NotNull(error);
            Assert.Equal((ushort)403, channel.CloseReason?.ReplyCode);
        }
    }

    [Fact]
    public async Task StartupVerifiesAndRabbitMqRoutesConfirmedAndDeadLetteredMessages()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var connectionUri = broker.ConnectionUri;
        var settings = Options.Create(new MessagingOptions { ConnectionUri = connectionUri.AbsoluteUri });
        using var startup = new RabbitMqTopologyStartup(settings, NullLogger<RabbitMqTopologyStartup>.Instance);
        await startup.StartAsync(ct);
        await startup.ExecuteTask!.WaitAsync(ct);

        var factory = new ConnectionFactory { Uri = connectionUri, AutomaticRecoveryEnabled = false };
        await using var connection = await factory.CreateConnectionAsync(ct);
        await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(
            publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), ct);
        var queue = await channel.QueueDeclarePassiveAsync(RabbitMqTopology.AuditQueue, ct);
        var deadLetters = await channel.QueueDeclarePassiveAsync(RabbitMqTopology.AuditDeadLetterQueue, ct);
        Assert.Equal((0u, 0u), (queue.MessageCount, queue.ConsumerCount));
        Assert.Equal((0u, 0u), (deadLetters.MessageCount, deadLetters.ConsumerCount));

        string[] supportedKeys = ["order.reserved", "order.confirmed", "order.cancelled", "order.expired", "inventory.adjusted"];
        var expected = new Dictionary<string, (string EventId, byte[] Body)>();
        foreach (var routingKey in supportedKeys)
        {
            var eventId = Guid.NewGuid().ToString("D");
            var body = JsonSerializer.SerializeToUtf8Bytes(new { eventId, eventType = routingKey });
            expected.Add(routingKey, (eventId, body));
            await channel.BasicPublishAsync(RabbitMqTopology.EventsExchange, routingKey, mandatory: true,
                new BasicProperties { MessageId = eventId, ContentType = "application/json", Persistent = true }, body, ct);
        }

        var unroutable = await Assert.ThrowsAsync<PublishReturnException>(() => channel.BasicPublishAsync(
            RabbitMqTopology.EventsExchange, "order.unknown", mandatory: true, body: "{}"u8.ToArray(), cancellationToken: ct).AsTask());
        Assert.Equal((ushort)312, unroutable.ReplyCode);
        Assert.Equal(RabbitMqTopology.EventsExchange, unroutable.Exchange);
        Assert.Equal("order.unknown", unroutable.RoutingKey);

        await RabbitMqTopology.DeclareAsync(connectionUri.AbsoluteUri, ct);
        await using (var incompatible = await connection.CreateChannelAsync(cancellationToken: ct))
        {
            var mismatch = await Assert.ThrowsAnyAsync<OperationInterruptedException>(() => incompatible.ExchangeDeclareAsync(
                RabbitMqTopology.EventsExchange, ExchangeType.Direct, durable: true, autoDelete: false, cancellationToken: ct));
            Assert.Equal<ushort?>(406, mismatch.ShutdownReason?.ReplyCode);
        }

        // A publisher confirmation alone cannot establish that both subscriptions received their copy.
        var analytics = expected.Where(item => item.Key != "inventory.adjusted").ToDictionary();
        for (var remaining = analytics.Count; remaining > 0; remaining--)
        {
            var delivered = await ReadAsync(channel, RabbitMqTopology.OrderAnalyticsQueue, ct);
            Assert.Equal(RabbitMqTopology.EventsExchange, delivered.Exchange);
            Assert.True(analytics.Remove(delivered.RoutingKey, out var original));
            Assert.Equal(original.EventId, delivered.BasicProperties.MessageId);
            Assert.Equal(original.Body, delivered.Body.ToArray());
            Assert.True(delivered.BasicProperties.Persistent);
            await channel.BasicAckAsync(delivered.DeliveryTag, multiple: false, ct);
        }

        Assert.Empty(analytics);
        Assert.Null(await channel.BasicGetAsync(RabbitMqTopology.OrderAnalyticsQueue, autoAck: false, ct));
        for (var count = 0; count < supportedKeys.Length; count++)
        {
            var delivered = await ReadAsync(channel, RabbitMqTopology.AuditQueue, ct);
            Assert.Equal(RabbitMqTopology.EventsExchange, delivered.Exchange);
            Assert.True(expected.Remove(delivered.RoutingKey, out var original));
            Assert.Equal(original.EventId, delivered.BasicProperties.MessageId);
            Assert.Equal(original.Body, delivered.Body.ToArray());
            Assert.True(delivered.BasicProperties.Persistent);

            if (delivered.RoutingKey == "order.expired")
            {
                await channel.BasicRejectAsync(delivered.DeliveryTag, requeue: false, ct);
                var deadLetter = await ReadAsync(channel, RabbitMqTopology.AuditDeadLetterQueue, ct);
                Assert.Equal(RabbitMqTopology.DeadLetterExchange, deadLetter.Exchange);
                Assert.Equal(RabbitMqTopology.AuditDeadLetterRoutingKey, deadLetter.RoutingKey);
                Assert.Equal(original.EventId, deadLetter.BasicProperties.MessageId);
                Assert.Equal(original.Body, deadLetter.Body.ToArray());
                Assert.True(deadLetter.BasicProperties.Persistent);
                Assert.True(deadLetter.BasicProperties.Headers?.ContainsKey("x-death"));
                await channel.BasicAckAsync(deadLetter.DeliveryTag, multiple: false, ct);
            }
            else
            {
                await channel.BasicAckAsync(delivered.DeliveryTag, multiple: false, ct);
            }
        }

        Assert.Empty(expected);
        Assert.Null(await channel.BasicGetAsync(RabbitMqTopology.OrderAnalyticsDeadLetterQueue, autoAck: false, ct));
        Assert.Null(await channel.BasicGetAsync(RabbitMqTopology.AuditQueue, autoAck: false, ct));
        Assert.Null(await channel.BasicGetAsync(RabbitMqTopology.AuditDeadLetterQueue, autoAck: false, ct));
    }

    private static async Task<BasicGetResult> ReadAsync(IChannel channel, string queue, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var message = await channel.BasicGetAsync(queue, autoAck: false, timeout.Token);
        while (message is null)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(25), timeout.Token);
            message = await channel.BasicGetAsync(queue, autoAck: false, timeout.Token);
        }

        return message;
    }
}
