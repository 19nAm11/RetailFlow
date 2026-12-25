using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Messaging;
using RetailFlow.Infrastructure.Observability;
using RetailFlow.Worker;
using Xunit;

namespace RetailFlow.IntegrationTests;

[Collection(nameof(RabbitMqTopologyTests))]
[Trait("Category", "RabbitMQ")]
public sealed class RabbitMqAuditConsumerTests : IAsyncLifetime
{
    private readonly RabbitMqTestBroker broker = new();

    public Task InitializeAsync() => broker.StartAsync();

    public async Task DisposeAsync() => await broker.DisposeAsync();

    [Fact]
    public async Task PrefetchBoundsUnsettledDeliveriesAndSuccessfulHandlersAreAcknowledged()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        await using var connection = await ConnectAsync(ct);
        await using var channel = await CreatePublisherAsync(connection, ct);
        await RabbitMqTopology.DeclareAsync(channel, ct);
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var started = new TaskCompletionSource<AuditDelivery>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCompleted = new TaskCompletionSource<AuditDelivery>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new AcknowledgementProbe();
        using var host = CreateHost(async (message, cancellationToken) =>
        {
            if (message.MessageId == firstId.ToString("D"))
            {
                started.TrySetResult(message);
                await release.Task.WaitAsync(cancellationToken);
            }
            else
            {
                secondCompleted.TrySetResult(message);
            }

            return AuditDeliveryOutcome.Acknowledge;
        }, probe);
        await host.StartAsync(ct);
        try
        {
            await PublishAsync(channel, firstId, ct);
            var first = await started.Task.WaitAsync(ct);
            Assert.Equal(firstId.ToString("D"), first.MessageId);
            Assert.Equal("inventory.adjusted", first.RoutingKey);
            Assert.Equal("application/json", first.ContentType);
            Assert.Equal("{}"u8.ToArray(), first.Body.ToArray());
            await PublishAsync(channel, secondId, ct);
            var queue = await channel.QueueDeclarePassiveAsync(RabbitMqTopology.AuditQueue, ct);
            Assert.Equal((1u, 1u), (queue.MessageCount, queue.ConsumerCount));
            Assert.False(secondCompleted.Task.IsCompleted);

            release.SetResult();
            Assert.Equal(secondId.ToString("D"), (await secondCompleted.Task.WaitAsync(ct)).MessageId);
            await probe.WaitForPriorAcknowledgementAsync(channel, ct);
        }
        finally
        {
            release.TrySetResult();
            await host.StopAsync(CancellationToken.None);
        }

        await probe.AssertOnlyProbeCanRemainAsync(channel, ct);
    }

    [Fact]
    public async Task TransientHandlerExceptionReturnsDeliveryAndRetryIsAcknowledged()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        await using var connection = await ConnectAsync(ct);
        await using var channel = await CreatePublisherAsync(connection, ct);
        await RabbitMqTopology.DeclareAsync(channel, ct);
        var attempted = new TaskCompletionSource<AuditDelivery>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource<AuditDelivery>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new AcknowledgementProbe();
        using var host = CreateHost((message, _) =>
        {
            if (attempted.TrySetResult(message))
            {
                throw new IOException("Simulated transient handler failure.");
            }

            finished.TrySetResult(message);
            return Task.FromResult(AuditDeliveryOutcome.Acknowledge);
        }, probe);
        await host.StartAsync(ct);
        try
        {
            var id = Guid.NewGuid();
            await PublishAsync(channel, id, ct);
            Assert.False((await attempted.Task.WaitAsync(ct)).Redelivered);
            var retry = await finished.Task.WaitAsync(ct);
            Assert.Equal(id.ToString("D"), retry.MessageId);
            Assert.True(retry.Redelivered);
            await probe.WaitForPriorAcknowledgementAsync(channel, ct);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }

        await probe.AssertOnlyProbeCanRemainAsync(channel, ct);
        Assert.Null(await channel.BasicGetAsync(RabbitMqTopology.AuditDeadLetterQueue, autoAck: false, ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PermanentRejectionDeadLettersTheDeliveryWithoutRetry(bool databaseConstraintFailure)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        await using var connection = await ConnectAsync(ct);
        await using var channel = await CreatePublisherAsync(connection, ct);
        await RabbitMqTopology.DeclareAsync(channel, ct);
        var attempts = 0;
        using var host = CreateHost((_, _) =>
        {
            Interlocked.Increment(ref attempts);
            if (databaseConstraintFailure)
            {
                throw new PostgresException("Simulated constraint failure.", "ERROR", "ERROR", PostgresErrorCodes.CheckViolation);
            }

            return Task.FromResult(AuditDeliveryOutcome.Reject);
        });
        await host.StartAsync(ct);
        try
        {
            var id = Guid.NewGuid();
            await PublishAsync(channel, id, ct);
            var deadLetter = await ReadDeadLetterAsync(channel, ct);
            Assert.Equal(id.ToString("D"), deadLetter.BasicProperties.MessageId);
            Assert.Equal(RabbitMqTopology.AuditDeadLetterRoutingKey, deadLetter.RoutingKey);
            Assert.Equal(1, Volatile.Read(ref attempts));
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }

        Assert.Null(await channel.BasicGetAsync(RabbitMqTopology.AuditQueue, autoAck: false, ct));
    }

    [Fact]
    public async Task TransientDatabaseFailuresBackOffAndAllowConfirmedReplayAfterExhaustion()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var ct = timeout.Token;
        await using var connection = await ConnectAsync(ct);
        await using var channel = await CreatePublisherAsync(connection, ct);
        await RabbitMqTopology.DeclareAsync(channel, ct);
        var attempts = new ConcurrentQueue<(long StartedAt, AuditDelivery Message)>();
        using var metrics = new MessagingMetricProbe();
        using var host = CreateHost((message, _) =>
        {
            attempts.Enqueue((Stopwatch.GetTimestamp(), message));
            throw new PostgresException("Simulated serialization failure.", "ERROR", "ERROR", PostgresErrorCodes.SerializationFailure);
        });
        await host.StartAsync(ct);
        var id = Guid.NewGuid();
        BasicGetResult deadLetter;
        try
        {
            await PublishAsync(channel, id, ct);
            deadLetter = await ReadDeadLetterAsync(channel, ct, autoAck: false);
            Assert.Equal(id.ToString("D"), deadLetter.BasicProperties.MessageId);
            Assert.Equal("{}"u8.ToArray(), deadLetter.Body.ToArray());

            var deliveries = attempts.ToArray();
            Assert.Equal(4, deliveries.Length);
            Assert.All(deliveries, attempt => Assert.Equal(id.ToString("D"), attempt.Message.MessageId));
            Assert.False(deliveries[0].Message.Redelivered);
            Assert.All(deliveries.Skip(1), attempt => Assert.True(attempt.Message.Redelivered));
            for (var index = 1; index < deliveries.Length; index++)
            {
                var elapsed = Stopwatch.GetElapsedTime(deliveries[index - 1].StartedAt, deliveries[index].StartedAt);
                Assert.True(elapsed >= TimeSpan.FromMilliseconds((1 << (index - 1)) * 1000 - 100));
            }
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }

        Assert.Null(await channel.BasicGetAsync(RabbitMqTopology.AuditQueue, autoAck: false, ct));
        await using var replayChannel = await CreatePublisherAsync(connection, ct);
        await replayChannel.BasicPublishAsync(RabbitMqTopology.EventsExchange, "inventory.adjusted", mandatory: true,
            new BasicProperties
            {
                MessageId = deadLetter.BasicProperties.MessageId,
                CorrelationId = deadLetter.BasicProperties.CorrelationId,
                ContentType = deadLetter.BasicProperties.ContentType,
                Persistent = true
            }, deadLetter.Body, ct);
        await channel.BasicAckAsync(deadLetter.DeliveryTag, multiple: false, ct);

        var replayed = Assert.IsType<BasicGetResult>(await channel.BasicGetAsync(RabbitMqTopology.AuditQueue, autoAck: true, ct));
        Assert.Equal(3d, metrics.Sum("retailflow.messaging.retry.attempts", ("stage", "consume"), ("queue", RabbitMqTopology.AuditQueue)));
        Assert.Equal(3d, metrics.Sum("retailflow.consumer.failures", ("reason", "transient"), ("queue", RabbitMqTopology.AuditQueue)));
        Assert.Equal(1d, metrics.Sum("retailflow.consumer.failures", ("reason", "retry_budget_unavailable"), ("queue", RabbitMqTopology.AuditQueue)));
        Assert.Equal(id.ToString("D"), replayed.BasicProperties.MessageId);
        Assert.Equal(id.ToString("D"), replayed.BasicProperties.CorrelationId);
        Assert.Equal(deadLetter.Body.ToArray(), replayed.Body.ToArray());
        Assert.False(replayed.Redelivered);
        Assert.Null(await channel.BasicGetAsync(RabbitMqTopology.AuditDeadLetterQueue, autoAck: false, ct));
    }

    [Fact]
    public async Task ShutdownCancelsAnInFlightHandlerAndRestartReceivesItsUnacknowledgedDelivery()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        await using var connection = await ConnectAsync(ct);
        await using var channel = await CreatePublisherAsync(connection, ct);
        await RabbitMqTopology.DeclareAsync(channel, ct);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restartEventId = Guid.NewGuid();
        using (var first = CreateHost(async (_, cancellationToken) =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return AuditDeliveryOutcome.Acknowledge;
            }
            finally
            {
                cancelled.TrySetResult();
            }
        }))
        {
            await first.StartAsync(ct);
            try
            {
                await PublishAsync(channel, restartEventId, ct);
                await started.Task.WaitAsync(ct);
            }
            finally
            {
                await first.StopAsync(ct);
            }
        }

        await cancelled.Task.WaitAsync(ct);
        var received = new TaskCompletionSource<AuditDelivery>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new AcknowledgementProbe();
        using var restarted = CreateHost((message, _) =>
        {
            received.TrySetResult(message);
            return Task.FromResult(AuditDeliveryOutcome.Acknowledge);
        }, probe);
        await restarted.StartAsync(ct);
        try
        {
            var replay = await received.Task.WaitAsync(ct);
            Assert.Equal(restartEventId.ToString("D"), replay.MessageId);
            Assert.True(replay.Redelivered);
            await probe.WaitForPriorAcknowledgementAsync(channel, ct);
        }
        finally
        {
            await restarted.StopAsync(ct);
        }

        await probe.AssertOnlyProbeCanRemainAsync(channel, ct);
    }

    [Fact]
    public async Task BrokerCancellationReconnectsAfterOperatorRestoresTheQueue()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = timeout.Token;
        await using var connection = await ConnectAsync(ct);
        await using var channel = await CreatePublisherAsync(connection, ct);
        await RabbitMqTopology.DeclareAsync(channel, ct);
        var workerUri = await broker.CreateRestrictedAccountAsync("worker", ct);
        var logs = new OperationalCapture(LogService.Worker);
        var received = new TaskCompletionSource<AuditDelivery>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new AcknowledgementProbe();
        using var host = CreateHost((message, _) =>
        {
            received.TrySetResult(message);
            return Task.FromResult(AuditDeliveryOutcome.Acknowledge);
        }, probe, workerUri, logs);
        await host.StartAsync(ct);
        try
        {
            await WaitForConsumerAsync(connection, ct);
            var queue = await channel.QueueDeclarePassiveAsync(RabbitMqTopology.AuditQueue, ct);
            Assert.Equal(0u, queue.MessageCount);
            // RabbitMQ does not support conditional deletion for quorum queues. This vhost is disposable.
            await channel.QueueDeleteAsync(RabbitMqTopology.AuditQueue, ifUnused: false, ifEmpty: false, cancellationToken: ct);
            // Observe an unsuccessful runtime reconnect before the operator restores the topology.
            while (!logs.Records.Any(record => record.GetProperty("Code").GetInt32() == (int)LogCode.ConsumerConnectionFailed))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
            }
            await using (var missing = await connection.CreateChannelAsync(cancellationToken: ct))
            {
                var denied = await Assert.ThrowsAnyAsync<OperationInterruptedException>(() =>
                    missing.QueueDeclarePassiveAsync(RabbitMqTopology.AuditQueue, ct));
                Assert.Equal<ushort?>(404, denied.ShutdownReason?.ReplyCode);
            }
            await RabbitMqTopology.DeclareAsync(channel, ct);
            await WaitForConsumerAsync(connection, ct);
            var id = Guid.NewGuid();
            await PublishAsync(channel, id, ct);
            Assert.Equal(id.ToString("D"), (await received.Task.WaitAsync(ct)).MessageId);
            await probe.WaitForPriorAcknowledgementAsync(channel, ct);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }

        await probe.AssertOnlyProbeCanRemainAsync(channel, ct);
    }

    [Fact]
    public async Task MissingHandlerKeepsEventsAvailableForAConfiguredConsumer()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        await using var connection = await ConnectAsync(ct);
        await using var channel = await CreatePublisherAsync(connection, ct);
        await RabbitMqTopology.DeclareAsync(channel, ct);
        using var host = CreateHost();
        await host.StartAsync(ct);
        var worker = Assert.IsType<RabbitMqAuditConsumer>(host.Services.GetServices<IHostedService>().Single());
        await worker.ExecuteTask!.WaitAsync(ct);

        var id = Guid.NewGuid();
        await PublishAsync(channel, id, ct);
        var pending = await channel.QueueDeclarePassiveAsync(RabbitMqTopology.AuditQueue, ct);
        Assert.Equal((1u, 0u), (pending.MessageCount, pending.ConsumerCount));
        var stored = Assert.IsType<BasicGetResult>(await channel.BasicGetAsync(RabbitMqTopology.AuditQueue, autoAck: true, ct));
        Assert.Equal(id.ToString("D"), stored.BasicProperties.MessageId);
        await host.StopAsync(ct);
    }

    private IHost CreateHost(Func<AuditDelivery, CancellationToken, Task<AuditDeliveryOutcome>>? handle = null,
        AcknowledgementProbe? probe = null, Uri? workerUri = null, OperationalCapture? logs = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = "Host=localhost;Database=unused_test_database",
            ["Messaging:ConnectionUri"] = (workerUri ?? broker.ConnectionUri).AbsoluteUri,
            ["Messaging:ConsumerPrefetch"] = "1"
        });
        builder.Services.AddRetailFlowWorkerOptions(builder.Configuration);
        if (logs is not null)
        {
            builder.Logging.AddProvider(logs);
        }
        MessagingMetrics.AddTo(builder.Services);
        if (handle is not null)
        {
            builder.Services.AddScoped<IAuditEventHandler>(_ => new TestHandler(handle, probe));
        }

        builder.Services.AddHostedService<RabbitMqAuditConsumer>();
        return builder.Build();
    }

    private Task<IConnection> ConnectAsync(CancellationToken ct) =>
        new ConnectionFactory { Uri = broker.ConnectionUri, AutomaticRecoveryEnabled = false }.CreateConnectionAsync(ct);

    private static Task<IChannel> CreatePublisherAsync(IConnection connection, CancellationToken ct) =>
        connection.CreateChannelAsync(new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), ct);

    private static ValueTask PublishAsync(IChannel channel, Guid id, CancellationToken ct) =>
        channel.BasicPublishAsync(RabbitMqTopology.EventsExchange, "inventory.adjusted", mandatory: true,
            new BasicProperties
            {
                MessageId = id.ToString("D"),
                CorrelationId = id.ToString("D"),
                ContentType = "application/json",
                Persistent = true
            }, "{}"u8.ToArray(), ct);

    private static async Task<BasicGetResult> ReadDeadLetterAsync(IChannel channel, CancellationToken ct, bool autoAck = true)
    {
        while (true)
        {
            var message = await channel.BasicGetAsync(RabbitMqTopology.AuditDeadLetterQueue, autoAck, ct);
            if (message is not null)
            {
                return message;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
        }
    }

    private static async Task WaitForConsumerAsync(IConnection connection, CancellationToken ct)
    {
        while (true)
        {
            await using var channel = await connection.CreateChannelAsync(cancellationToken: ct);
            try
            {
                var result = await channel.QueueDeclarePassiveAsync(RabbitMqTopology.AuditQueue, ct);
                if (result.ConsumerCount == 1)
                {
                    return;
                }
            }
            catch (OperationInterruptedException error) when (error.ShutdownReason?.ReplyCode == 404)
            {
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
        }
    }

    private sealed class AcknowledgementProbe
    {
        private readonly Guid id = Guid.NewGuid();
        private readonly TaskCompletionSource received = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsProbe(string? messageId)
        {
            if (messageId != id.ToString("D"))
            {
                return false;
            }

            received.TrySetResult();
            return true;
        }

        public async Task WaitForPriorAcknowledgementAsync(IChannel channel, CancellationToken ct)
        {
            // Test hosts have one credit, so the probe cannot reach the handler until the preceding delivery is settled.
            await PublishAsync(channel, id, ct);
            await received.Task.WaitAsync(ct);
        }

        public async Task AssertOnlyProbeCanRemainAsync(IChannel channel, CancellationToken ct)
        {
            var remaining = await channel.BasicGetAsync(RabbitMqTopology.AuditQueue, autoAck: true, ct);
            if (remaining is not null)
            {
                Assert.Equal(id.ToString("D"), remaining.BasicProperties.MessageId);
                Assert.Null(await channel.BasicGetAsync(RabbitMqTopology.AuditQueue, autoAck: false, ct));
            }
        }
    }

    private sealed class TestHandler(Func<AuditDelivery, CancellationToken, Task<AuditDeliveryOutcome>> handle,
        AcknowledgementProbe? probe) : IAuditEventHandler
    {
        public Task<AuditDeliveryOutcome> HandleAsync(AuditDelivery delivery, CancellationToken cancellationToken) =>
            probe?.IsProbe(delivery.MessageId) == true
                ? Task.FromResult(AuditDeliveryOutcome.Acknowledge)
                : handle(delivery, cancellationToken);
    }
}
