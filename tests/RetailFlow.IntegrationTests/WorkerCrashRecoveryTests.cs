using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RetailFlow.Application.Events;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Messaging;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Infrastructure.Persistence.Entities;
using RetailFlow.Worker;
using Xunit;
using Xunit.Abstractions;

namespace RetailFlow.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
[Trait("Category", "RabbitMQ")]
public sealed class WorkerCrashRecoveryTests(PostgreSqlTestDatabase database, ITestOutputHelper output)
{
    private const string ConsumerName = "worker-crash-probe";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PublisherRestartRecoversClaimAndConsumerAppliesEffectOnce(bool afterBrokerConfirmation) =>
        RunAsync(async (db, broker, channel, message, ct) =>
        {
            var checkpoint = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var first = CreatePublisher(db, broker, services => services.AddScoped<IOutboxPublisher>(provider =>
                       new InterruptedPublisher(provider.GetRequiredService<RabbitMqOutboxPublisher>(), afterBrokerConfirmation, checkpoint))))
            {
                await first.StartAsync(ct);
                try
                {
                    Assert.Equal(message.EventId, await checkpoint.Task.WaitAsync(ct));
                }
                finally
                {
                    await first.StopAsync(CancellationToken.None);
                }
            }

            var abandoned = await db.OutboxEvents.AsNoTracking().SingleAsync(ct);
            var claim = Assert.IsType<Guid>(abandoned.ClaimToken);
            Assert.Equal(message.EventId, abandoned.EventId);
            Assert.Equal(1, abandoned.AttemptCount);
            Assert.Null(abandoned.PublishedAtUtc);
            Assert.Null(abandoned.QuarantinedAtUtc);
            Assert.Null(abandoned.LastErrorCode);
            await AssertSourceOrderAsync(db, message, ct);
            await AssertEffectAsync(db, message, expected: 0, ct);
            uint copiesBeforeRestart = afterBrokerConfirmation ? 1u : 0u;
            Assert.Equal(copiesBeforeRestart, (await channel.QueueDeclarePassiveAsync(RabbitMqTopology.AuditQueue, ct)).MessageCount);
            output.WriteLine($"event={message.EventId} publisher interrupted attempt=1 published=false claimed=true ready={copiesBeforeRestart}");

            // Advance only the abandoned claim so the replacement executes the real lease recovery path immediately.
            Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE retailflow.outbox_events SET claimed_at = occurred_at, dispatch_after_at = statement_timestamp()
                WHERE event_id = {message.EventId} AND claim_token = {claim} AND published_at IS NULL
                """, ct));
            await PublishOutboxAsync(db, broker, message, expectedAttempts: 2, ct);
            Assert.Equal(copiesBeforeRestart + 1, (await channel.QueueDeclarePassiveAsync(RabbitMqTopology.AuditQueue, ct)).MessageCount);
            output.WriteLine($"event={message.EventId} replacement published=true attempts=2 ready={copiesBeforeRestart + 1}");

            var expected = new List<(bool, ProcessedMessageOutcome)> { (false, ProcessedMessageOutcome.Committed) };
            if (afterBrokerConfirmation)
            {
                expected.Add((false, ProcessedMessageOutcome.Duplicate));
            }

            await ConsumeAndVerifyAsync(db, broker, channel, message, expected, ct);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ConsumerRestartRedeliversAndKeepsExactlyOneEffect(bool afterDatabaseCommit) =>
        RunAsync(async (db, broker, channel, message, ct) =>
        {
            await PublishOutboxAsync(db, broker, message, expectedAttempts: 1, ct);
            var checkpoint = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var unwound = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var first = CreateConsumer(db, broker, async (processor, delivery, token) =>
                   {
                       try
                       {
                           var outcome = await ProcessAsync(processor, delivery, message, async (transaction, cancellation) =>
                           {
                               await ApplyEffectAsync(transaction, cancellation);
                               if (!afterDatabaseCommit)
                               {
                                   await InterruptAsync(cancellation);
                               }
                           }, token);
                           Assert.Equal(ProcessedMessageOutcome.Committed, outcome);
                           await InterruptAsync(token);
                           return AuditDeliveryOutcome.Acknowledge;
                       }
                       finally
                       {
                           unwound.TrySetResult();
                       }
                   }))
            {
                await first.StartAsync(ct);
                try
                {
                    await checkpoint.Task.WaitAsync(ct);
                    await AssertEffectAsync(db, message, afterDatabaseCommit ? 1 : 0, ct);
                }
                finally
                {
                    await first.StopAsync(CancellationToken.None);
                }

                await unwound.Task.WaitAsync(ct);
            }

            var effectsAfterStop = afterDatabaseCommit ? 1 : 0;
            await AssertEffectAsync(db, message, effectsAfterStop, ct);
            output.WriteLine($"event={message.EventId} consumer interrupted committed={afterDatabaseCommit} receipts={effectsAfterStop} effects={effectsAfterStop}");

            // Send the same event a second time after seeing the broker return the unsettled original to the queue.
            while ((await channel.QueueDeclarePassiveAsync(RabbitMqTopology.AuditQueue, ct)).MessageCount == 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
            }

            Assert.Equal(1u, (await channel.QueueDeclarePassiveAsync(RabbitMqTopology.AuditQueue, ct)).MessageCount);
            await channel.BasicPublishAsync(RabbitMqTopology.EventsExchange, message.EventType, mandatory: true,
                new BasicProperties
                {
                    MessageId = message.EventId.ToString("D"),
                    CorrelationId = message.CorrelationId.ToString("D"),
                    Persistent = true
                }, JsonSerializer.SerializeToUtf8Bytes(message, IntegrationEventJsonContext.Default.IntegrationEventEnvelope), ct);

            await ConsumeAndVerifyAsync(db, broker, channel, message,
                [(true, afterDatabaseCommit ? ProcessedMessageOutcome.Duplicate : ProcessedMessageOutcome.Committed),
                    (false, ProcessedMessageOutcome.Duplicate)], ct);

            async Task InterruptAsync(CancellationToken token)
            {
                checkpoint.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
        });

    private async Task RunAsync(Func<RetailFlowDbContext, Uri, IChannel, IntegrationEventEnvelope, CancellationToken, Task> scenario)
    {
        await using var broker = new RabbitMqTestBroker();
        await broker.StartAsync();
        await database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var message = await CommitOrderAsync(db, options, ct);
            var factory = new ConnectionFactory { Uri = broker.ConnectionUri, AutomaticRecoveryEnabled = false };
            await using var connection = await factory.CreateConnectionAsync(ct);
            await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(true, true), ct);
            await RabbitMqTopology.DeclareAsync(channel, ct);
            await scenario(db, broker.ConnectionUri, channel, message, ct);
            await AssertSourceOrderAsync(db, message, ct);
        });
    }

    private async Task ConsumeAndVerifyAsync(RetailFlowDbContext db, Uri broker, IChannel channel, IntegrationEventEnvelope message,
        IReadOnlyList<(bool Redelivered, ProcessedMessageOutcome Outcome)> expected, CancellationToken ct)
    {
        var markerId = Guid.NewGuid().ToString("D");
        var marker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deliveries = Channel.CreateUnbounded<(bool, ProcessedMessageOutcome)>();
        using var consumer = CreateConsumer(db, broker, async (processor, delivery, token) =>
        {
            if (delivery.MessageId == markerId)
            {
                marker.TrySetResult();
                return AuditDeliveryOutcome.Acknowledge;
            }

            var outcome = await ProcessAsync(processor, delivery, message, ApplyEffectAsync, token);
            await deliveries.Writer.WriteAsync((delivery.Redelivered, outcome), token);
            return AuditDeliveryOutcome.Acknowledge;
        });

        await channel.BasicPublishAsync("", RabbitMqTopology.AuditQueue, mandatory: true,
            new BasicProperties { MessageId = markerId }, ReadOnlyMemory<byte>.Empty, ct);
        await consumer.StartAsync(ct);
        try
        {
            // Prefetch of one makes the marker a barrier after RabbitMQ receives all preceding acknowledgements.
            await marker.Task.WaitAsync(ct);
            foreach (var expectedDelivery in expected)
            {
                Assert.True(deliveries.Reader.TryRead(out var actual));
                Assert.Equal(expectedDelivery, actual);
                output.WriteLine($"event={message.EventId} redelivered={actual.Item1} outcome={actual.Item2}");
            }

            Assert.False(deliveries.Reader.TryRead(out _));
            await AssertEffectAsync(db, message, expected: 1, ct);
        }
        finally
        {
            await consumer.StopAsync(CancellationToken.None);
        }

        var remaining = await channel.BasicGetAsync(RabbitMqTopology.AuditQueue, autoAck: true, ct);
        if (remaining is not null)
        {
            Assert.Equal(markerId, remaining.BasicProperties.MessageId);
            Assert.Null(await channel.BasicGetAsync(RabbitMqTopology.AuditQueue, autoAck: false, ct));
        }

        Assert.Equal(0u, (await channel.QueueDeclarePassiveAsync(RabbitMqTopology.AuditDeadLetterQueue, ct)).MessageCount);
        output.WriteLine($"event={message.EventId} receipts=1 effects=1 pending=0 deadLettered=0");
    }

    private static async Task<IntegrationEventEnvelope> CommitOrderAsync(RetailFlowDbContext db,
        DbContextOptions<RetailFlowDbContext> options, CancellationToken ct)
    {
        await db.Database.MigrateAsync(ct);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE worker_crash_probe (effect_count integer NOT NULL);
            INSERT INTO worker_crash_probe (effect_count) VALUES (0);
            """, ct);
        var now = DateTime.UtcNow;
        var store = new Store(Guid.NewGuid(), "CRASH-TEST", "Fixture Store", "Tampa", "FL", "US", now);
        var product = new Product(Guid.NewGuid(), "CRASH-SKU", "Fixture Product", null, 12.34m, now);
        var actor = new UserAccount
        {
            Id = Guid.NewGuid(),
            IdentityIssuer = "https://identity.invalid",
            IdentitySubject = "worker-crash-test",
            CreatedAt = now
        };
        db.AddRange(store, product, actor, new InventoryBalance(store.Id, product.Id, now, onHand: 5));
        await db.SaveChangesAsync(ct);

        var correlationId = Guid.NewGuid();
        var create = new PostgresOrderCreation(new IdempotencyExecutor(options), Options.Create(new OperationalOptions()));
        var result = await create.CreateAsync(actor.Id, store.Id, Guid.NewGuid().ToString("N"), [(product.Id, 2)], correlationId, ct);
        var orderId = Assert.IsType<Guid>(result.Response?.OrderId);
        var row = await db.OutboxEvents.AsNoTracking().SingleAsync(ct);
        Assert.Equal(orderId, row.OrderId);
        Assert.Equal(orderId, row.AggregateId);
        Assert.Equal(OrderReserved.EventType, row.EventType);
        Assert.Equal(OrderReserved.SchemaVersion, row.SchemaVersion);
        Assert.Equal(0, row.AttemptCount);
        Assert.Null(row.PublishedAtUtc);
        using var json = JsonDocument.Parse(row.Payload);
        Assert.Equal(correlationId, json.RootElement.GetProperty("correlationId").GetGuid());
        var envelope = new IntegrationEventEnvelope(row.EventId, row.EventType, row.SchemaVersion, row.AggregateId,
            row.CreatedAtUtc, correlationId, json.RootElement.Clone());
        await AssertSourceOrderAsync(db, envelope, ct);
        return envelope;
    }

    private static async Task AssertSourceOrderAsync(RetailFlowDbContext db, IntegrationEventEnvelope message, CancellationToken ct)
    {
        var order = await db.Orders.AsNoTracking().SingleAsync(ct);
        Assert.Equal(message.AggregateId, order.Id);
        Assert.Equal(OrderStatus.Reserved, order.Status);
        Assert.Equal(message.EventId, await db.OutboxEvents.Select(row => row.EventId).SingleAsync(ct));
    }

    private static async Task PublishOutboxAsync(RetailFlowDbContext db, Uri broker, IntegrationEventEnvelope message,
        int expectedAttempts, CancellationToken ct)
    {
        using var publisher = CreatePublisher(db, broker);
        await publisher.StartAsync(ct);
        try
        {
            while (true)
            {
                var row = await db.OutboxEvents.AsNoTracking().SingleAsync(ct);
                Assert.Equal(message.EventId, row.EventId);
                Assert.Null(row.QuarantinedAtUtc);
                if (row.PublishedAtUtc is not null)
                {
                    Assert.Equal(expectedAttempts, row.AttemptCount);
                    Assert.Null(row.ClaimToken);
                    Assert.Null(row.LastErrorCode);
                    return;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
            }
        }
        finally
        {
            await publisher.StopAsync(CancellationToken.None);
        }
    }

    private static Task<int> ApplyEffectAsync(RetailFlowDbContext db, CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync("UPDATE worker_crash_probe SET effect_count = effect_count + 1", ct);

    private static async Task AssertEffectAsync(RetailFlowDbContext db, IntegrationEventEnvelope message, int expected, CancellationToken ct)
    {
        Assert.Equal(expected, await db.Database.SqlQueryRaw<int>("SELECT effect_count AS \"Value\" FROM worker_crash_probe").SingleAsync(ct));
        var receipts = await db.ProcessedMessages.AsNoTracking().ToArrayAsync(ct);
        Assert.Equal(expected, receipts.Length);
        if (expected == 1)
        {
            var receipt = Assert.Single(receipts);
            Assert.Equal(ConsumerName, receipt.ConsumerName);
            Assert.Equal(message.EventId, receipt.EventId);
        }
    }

    private static Task<ProcessedMessageOutcome> ProcessAsync(PostgresProcessedMessages processor, AuditDelivery delivery,
        IntegrationEventEnvelope expected, Func<RetailFlowDbContext, CancellationToken, Task> apply, CancellationToken ct)
    {
        var decoded = JsonSerializer.Deserialize(delivery.Body.Span, IntegrationEventJsonContext.Default.IntegrationEventEnvelope);
        Assert.NotNull(decoded);
        Assert.Equal(expected.EventId.ToString("D"), delivery.MessageId);
        Assert.Equal(expected.CorrelationId.ToString("D"), delivery.CorrelationId);
        Assert.Equal(expected.EventType, delivery.RoutingKey);
        Assert.Equal(expected, decoded with { Payload = expected.Payload });
        Assert.True(JsonElement.DeepEquals(expected.Payload, decoded.Payload));
        return processor.ExecuteAsync(ConsumerName, decoded, apply, ct);
    }

    private static IHost CreatePublisher(RetailFlowDbContext db, Uri broker, Action<IServiceCollection>? configure = null)
    {
        var builder = CreateHostBuilder(db, broker);
        builder.Services.AddScoped<RabbitMqOutboxPublisher>();
        builder.Services.AddScoped<IOutboxPublisher, RabbitMqOutboxPublisher>();
        builder.Services.AddHostedService<OutboxWorker>();
        configure?.Invoke(builder.Services);
        return builder.Build();
    }

    private static IHost CreateConsumer(RetailFlowDbContext db, Uri broker,
        Func<PostgresProcessedMessages, AuditDelivery, CancellationToken, Task<AuditDeliveryOutcome>> handle)
    {
        var builder = CreateHostBuilder(db, broker);
        builder.Services.AddScoped<IAuditEventHandler>(provider => new ProbeHandler(provider.GetRequiredService<PostgresProcessedMessages>(), handle));
        builder.Services.AddHostedService<RabbitMqAuditConsumer>();
        return builder.Build();
    }

    private static HostApplicationBuilder CreateHostBuilder(RetailFlowDbContext db, Uri broker)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = db.Database.GetConnectionString(),
            ["Messaging:ConnectionUri"] = broker.AbsoluteUri,
            ["Messaging:ConsumerPrefetch"] = "1",
            ["Operations:OutboxBatchSize"] = "1"
        });
        builder.Services.AddRetailFlowWorkerOptions(builder.Configuration);
        MessagingMetrics.AddTo(builder.Services);
        builder.Services.AddRetailFlowPersistence();
        return builder;
    }

    private sealed class ProbeHandler(PostgresProcessedMessages processor,
        Func<PostgresProcessedMessages, AuditDelivery, CancellationToken, Task<AuditDeliveryOutcome>> handle) : IAuditEventHandler
    {
        public Task<AuditDeliveryOutcome> HandleAsync(AuditDelivery delivery, CancellationToken ct) => handle(processor, delivery, ct);
    }

    private sealed class InterruptedPublisher(RabbitMqOutboxPublisher publisher, bool afterConfirmation,
        TaskCompletionSource<Guid> checkpoint) : IOutboxPublisher
    {
        public async Task<OutboxPublishOutcome> PublishConfirmedAsync(IntegrationEventEnvelope message, CancellationToken ct)
        {
            if (afterConfirmation)
            {
                var outcome = await publisher.PublishConfirmedAsync(message, ct);
                if (outcome != OutboxPublishOutcome.Confirmed)
                {
                    checkpoint.TrySetException(new InvalidOperationException($"Expected a broker confirmation, received {outcome}."));
                    return outcome;
                }
            }

            checkpoint.TrySetResult(message.EventId);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return OutboxPublishOutcome.Unconfirmed;
        }
    }
}
