using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RabbitMQ.Client;
using RetailFlow.Application.Events;
using RetailFlow.Application.Inventory;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Messaging;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Worker;
using Xunit;

namespace RetailFlow.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
public sealed class ProcessedMessageTests(PostgreSqlTestDatabase database)
{
    [Fact]
    public Task DuplicateDeliverySkipsEffectsAndOtherConsumersProcessIndependently() =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await CreateEffectProbeAsync(db, ct);
            var processor = new PostgresProcessedMessages(options);
            var message = CreateEvent();

            Assert.Equal(ProcessedMessageOutcome.Committed, await processor.ExecuteAsync("audit", message, ApplyEffectAsync, ct));
            Assert.Equal(ProcessedMessageOutcome.Duplicate, await processor.ExecuteAsync("audit", message, ApplyEffectAsync, ct));
            Assert.Equal(ProcessedMessageOutcome.ConflictingEvent,
                await processor.ExecuteAsync("audit", message with { SchemaVersion = 2 }, ApplyEffectAsync, ct));
            Assert.Equal(1, await ReadEffectCountAsync(db, ct));

            Assert.Equal(ProcessedMessageOutcome.Committed, await processor.ExecuteAsync("reporting", message, ApplyEffectAsync, ct));
            Assert.Equal(2, await ReadEffectCountAsync(db, ct));
            Assert.Equal(2, await db.ProcessedMessages.CountAsync(row => row.EventId == message.EventId, ct));
        });

    [Fact]
    public Task ConcurrentDuplicatesWaitForTheFirstCommitAndApplyEffectsOnce() =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await CreateEffectProbeAsync(db, ct);
            var firstProcessor = new PostgresProcessedMessages(options);
            var secondProcessor = new PostgresProcessedMessages(options);
            var message = CreateEvent();
            var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = firstProcessor.ExecuteAsync("audit", message, async (transactionDb, token) =>
            {
                await ApplyEffectAsync(transactionDb, token);
                staged.TrySetResult();
                await release.Task.WaitAsync(token);
            }, ct);
            try
            {
                await staged.Task.WaitAsync(ct);
                var duplicate = secondProcessor.ExecuteAsync("audit", message, ApplyEffectAsync, ct);
                try
                {
                    await PostgreSqlTestDatabase.WaitForBlockedStatementsAsync(db, "INSERT INTO retailflow.processed_messages", ct);
                    Assert.False(duplicate.IsCompleted);
                    Assert.Equal(0, await ReadEffectCountAsync(db, ct));
                    Assert.Empty(await db.ProcessedMessages.ToListAsync(ct));
                }
                finally
                {
                    release.TrySetResult();
                    await Task.WhenAll(first, duplicate);
                }

                Assert.Equal(ProcessedMessageOutcome.Committed, await first);
                Assert.Equal(ProcessedMessageOutcome.Duplicate, await duplicate);
                Assert.Equal(1, await ReadEffectCountAsync(db, ct));
                Assert.Single(await db.ProcessedMessages.ToListAsync(ct));
            }
            finally
            {
                release.TrySetResult();
                await first;
            }
        });

    [Fact]
    public Task FailureAfterWritingAnEffectRollsBackItAndTheReceipt() =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await CreateEffectProbeAsync(db, ct);
            var processor = new PostgresProcessedMessages(options);
            var message = CreateEvent();
            await Assert.ThrowsAsync<InvalidOperationException>(() => processor.ExecuteAsync("audit", message, async (transactionDb, token) =>
            {
                await ApplyEffectAsync(transactionDb, token);
                throw new InvalidOperationException("Simulated handler failure.");
            }, ct));

            Assert.Equal(0, await ReadEffectCountAsync(db, ct));
            Assert.Empty(await db.ProcessedMessages.ToListAsync(ct));
            Assert.Equal(ProcessedMessageOutcome.Committed, await processor.ExecuteAsync("audit", message, ApplyEffectAsync, ct));
            Assert.Equal(1, await ReadEffectCountAsync(db, ct));
            Assert.Single(await db.ProcessedMessages.ToListAsync(ct));
        });

    [Fact]
    public Task InvalidMessageIdentityOrVersionDoesNotCreateAReceipt() =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync(ct);
            var handler = new ProcessedAuditEventHandler(new PostgresProcessedMessages(options));
            var message = CreateEvent();
            var delivery = new AuditDelivery(message.EventType, Guid.NewGuid().ToString("D"), null,
                "application/json", false, Serialize(message));
            Assert.Equal(AuditDeliveryOutcome.Reject, await handler.HandleAsync(delivery, ct));
            var futureVersion = delivery with { MessageId = message.EventId.ToString("D"), Body = Serialize(message with { SchemaVersion = 2 }) };
            Assert.Equal(AuditDeliveryOutcome.Reject, await handler.HandleAsync(futureVersion, ct));
            Assert.Empty(await db.ProcessedMessages.ToListAsync(ct));
        });

    [Fact]
    public Task MalformedVersionOnePayloadCannotClaimTheAuditReceipt() =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync(ct);
            var handler = new ProcessedAuditEventHandler(new PostgresProcessedMessages(options));
            var message = CreateEvent();
            var delivery = new AuditDelivery(message.EventType, message.EventId.ToString("D"), message.CorrelationId.ToString("D"),
                "application/json", false, Serialize(message));

            foreach (var payload in new[]
            {
                "{}",
                message.Payload.GetRawText().Replace(message.AggregateId.ToString("D"), Guid.NewGuid().ToString("D")),
                message.Payload.GetRawText().Replace(message.CorrelationId.ToString("D"), Guid.NewGuid().ToString("D")),
                message.Payload.GetRawText().Insert(1, "\"quantityDelta\":0,")
            })
            {
                using var invalid = JsonDocument.Parse(payload);
                var poisoned = delivery with { Body = Serialize(message with { Payload = invalid.RootElement }) };
                Assert.Equal(AuditDeliveryOutcome.Reject, await handler.HandleAsync(poisoned, ct));
            }

            Assert.Empty(await db.ProcessedMessages.ToListAsync(ct));
            Assert.Equal(AuditDeliveryOutcome.Acknowledge, await handler.HandleAsync(delivery, ct));
            Assert.Equal(message.EventId, await db.ProcessedMessages.Select(row => row.EventId).SingleAsync(ct));
        });

    [Fact]
    [Trait("Category", "RabbitMQ")]
    public async Task RestartAcknowledgesRedeliveryAfterCommitWithoutWritingAnotherReceipt()
    {
        await using var broker = new RabbitMqTestBroker();
        await broker.StartAsync();
        await database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync(ct);
            var connectionString = db.Database.GetConnectionString();
            var factory = new ConnectionFactory { Uri = broker.ConnectionUri, AutomaticRecoveryEnabled = false };
            await using var connection = await factory.CreateConnectionAsync(ct);
            await using var publisher = await connection.CreateChannelAsync(new CreateChannelOptions(
                publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), ct);
            await RabbitMqTopology.DeclareAsync(publisher, ct);
            var message = CreateEvent();
            var committed = new TaskCompletionSource<AuditDeliveryOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var first = CreateConsumer(connectionString, broker.ConnectionUri, async (_, outcome, token) =>
            {
                committed.TrySetResult(outcome);
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            });
            await first.StartAsync(ct);
            DateTime originalProcessedAt;
            try
            {
                await PublishAsync(publisher, message, ct);
                Assert.Equal(AuditDeliveryOutcome.Acknowledge, await committed.Task.WaitAsync(ct));
                var receipt = await db.ProcessedMessages.AsNoTracking().SingleAsync(ct);
                Assert.Equal(message.EventId, receipt.EventId);
                Assert.Equal(ProcessedAuditEventHandler.ConsumerName, receipt.ConsumerName);
                Assert.Equal("processed", receipt.ResultCode);
                originalProcessedAt = receipt.ProcessedAtUtc;
            }
            finally
            {
                // The business handler committed, but the transport has not received a result and cannot send an ACK.
                await first.StopAsync(CancellationToken.None);
            }

            await PublishAsync(publisher, message, ct);
            var observations = Channel.CreateUnbounded<(AuditDelivery Delivery, AuditDeliveryOutcome Outcome)>();
            using var restarted = CreateConsumer(connectionString, broker.ConnectionUri,
                (delivery, outcome, token) => observations.Writer.WriteAsync((delivery, outcome), token).AsTask());
            await restarted.StartAsync(ct);
            var probe = CreateEvent();
            try
            {
                var firstReplay = await observations.Reader.ReadAsync(ct);
                var secondReplay = await observations.Reader.ReadAsync(ct);
                Assert.Equal(message.EventId.ToString("D"), firstReplay.Delivery.MessageId);
                Assert.Equal(message.EventId.ToString("D"), secondReplay.Delivery.MessageId);
                Assert.True(firstReplay.Delivery.Redelivered || secondReplay.Delivery.Redelivered);
                Assert.Equal(AuditDeliveryOutcome.Acknowledge, firstReplay.Outcome);
                Assert.Equal(AuditDeliveryOutcome.Acknowledge, secondReplay.Outcome);

                // One prefetch credit makes delivery of this probe evidence that RabbitMQ received both preceding ACKs.
                await PublishAsync(publisher, probe, ct);
                var observedProbe = await observations.Reader.ReadAsync(ct);
                Assert.Equal(probe.EventId.ToString("D"), observedProbe.Delivery.MessageId);
                Assert.Equal(AuditDeliveryOutcome.Acknowledge, observedProbe.Outcome);
            }
            finally
            {
                await restarted.StopAsync(CancellationToken.None);
            }

            var remaining = await publisher.BasicGetAsync(RabbitMqTopology.AuditQueue, autoAck: true, ct);
            if (remaining is not null)
            {
                Assert.Equal(probe.EventId.ToString("D"), remaining.BasicProperties.MessageId);
                Assert.Null(await publisher.BasicGetAsync(RabbitMqTopology.AuditQueue, autoAck: false, ct));
            }

            var afterRestart = await db.ProcessedMessages.AsNoTracking().SingleAsync(row => row.EventId == message.EventId, ct);
            Assert.Equal(originalProcessedAt, afterRestart.ProcessedAtUtc);
            Assert.Equal(2, await db.ProcessedMessages.CountAsync(ct));
        });
    }

    private static async Task CreateEffectProbeAsync(RetailFlowDbContext db, CancellationToken ct)
    {
        await db.Database.MigrateAsync(ct);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE consumer_effect_probe (effect_count integer NOT NULL);
            INSERT INTO consumer_effect_probe (effect_count) VALUES (0);
            """, ct);
    }

    private static Task ApplyEffectAsync(RetailFlowDbContext db, CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync("UPDATE consumer_effect_probe SET effect_count = effect_count + 1", ct);

    private static Task<int> ReadEffectCountAsync(RetailFlowDbContext db, CancellationToken ct) =>
        db.Database.SqlQuery<int>($"SELECT effect_count AS \"Value\" FROM consumer_effect_probe").SingleAsync(ct);

    private static IntegrationEventEnvelope CreateEvent()
    {
        var storeId = Guid.NewGuid();
        var correlationId = Guid.NewGuid();
        var payload = new InventoryAdjusted(Guid.NewGuid(), storeId, Guid.NewGuid(), "receipt", 1, Guid.NewGuid(), correlationId);
        return new IntegrationEventEnvelope(Guid.NewGuid(), InventoryAdjusted.EventType, InventoryAdjusted.SchemaVersion, storeId,
            DateTime.UtcNow, correlationId, IntegrationEventJsonContext.SerializePayload(payload, IntegrationEventJsonContext.Default.InventoryAdjusted));
    }

    private static byte[] Serialize(IntegrationEventEnvelope message) =>
        JsonSerializer.SerializeToUtf8Bytes(message, IntegrationEventJsonContext.Default.IntegrationEventEnvelope);

    private static ValueTask PublishAsync(IChannel publisher, IntegrationEventEnvelope message, CancellationToken ct) =>
        publisher.BasicPublishAsync(RabbitMqTopology.EventsExchange, message.EventType, mandatory: true,
            new BasicProperties { MessageId = message.EventId.ToString("D"), CorrelationId = message.CorrelationId.ToString("D"), Persistent = true },
            Serialize(message), ct);

    private static IHost CreateConsumer(string? connectionString, Uri broker,
        Func<AuditDelivery, AuditDeliveryOutcome, CancellationToken, Task> observe)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = connectionString,
            ["Messaging:ConnectionUri"] = broker.AbsoluteUri,
            ["Messaging:ConsumerPrefetch"] = "1"
        });
        builder.Services.AddRetailFlowWorkerOptions(builder.Configuration);
        MessagingMetrics.AddTo(builder.Services);
        builder.Services.AddRetailFlowPersistence();
        builder.Services.AddScoped<ProcessedAuditEventHandler>();
        builder.Services.AddScoped<IAuditEventHandler>(provider =>
            new ObservedHandler(provider.GetRequiredService<ProcessedAuditEventHandler>(), observe));
        builder.Services.AddHostedService<RabbitMqAuditConsumer>();
        return builder.Build();
    }

    private sealed class ObservedHandler(ProcessedAuditEventHandler handler,
        Func<AuditDelivery, AuditDeliveryOutcome, CancellationToken, Task> observe) : IAuditEventHandler
    {
        public async Task<AuditDeliveryOutcome> HandleAsync(AuditDelivery delivery, CancellationToken cancellationToken)
        {
            var outcome = await handler.HandleAsync(delivery, cancellationToken);
            await observe(delivery, outcome, cancellationToken);
            return outcome;
        }
    }
}
