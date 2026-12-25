using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using RabbitMQ.Client;
using RetailFlow.Application.Events;
using RetailFlow.Application.Inventory;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Messaging;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Infrastructure.Persistence.Entities;
using RetailFlow.Worker;
using Xunit;

namespace RetailFlow.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
[Trait("Category", "Outbox")]
public sealed class OutboxWorkerTests(PostgreSqlTestDatabase database)
{
    [Fact]
    [Trait("Category", "RabbitMQ")]
    public async Task PublishesStoredEnvelopeAndMarksItOnlyAfterConfirmation()
    {
        await using var broker = new RabbitMqTestBroker();
        await broker.StartAsync();
        await database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var expected = Assert.Single(await SeedAsync(db, 1, ct));
            var confirmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var factory = new ConnectionFactory { Uri = broker.ConnectionUri, AutomaticRecoveryEnabled = false };
            await using var connection = await factory.CreateConnectionAsync(ct);
            await using var channel = await connection.CreateChannelAsync(cancellationToken: ct);
            using var metrics = new MessagingMetricProbe();
            using var host = CreateHost(db, broker.ConnectionUri, services => services.AddScoped<IOutboxPublisher>(provider =>
                new GatedPublisher(provider.GetRequiredService<RabbitMqOutboxPublisher>(), confirmed, finish)));
            await host.StartAsync(ct);
            try
            {
                await confirmed.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
                var duringPublish = await db.OutboxEvents.AsNoTracking().SingleAsync(ct);
                Assert.NotNull(duringPublish.ClaimToken);
                Assert.Null(duringPublish.PublishedAtUtc);
                Assert.Equal(0d, metrics.Sum("retailflow.outbox.published"));

                var delivery = Assert.IsType<BasicGetResult>(await channel.BasicGetAsync(RabbitMqTopology.AuditQueue, autoAck: false, ct));
                Assert.Equal(expected.EventType, delivery.RoutingKey);
                Assert.Equal(RabbitMqTopology.EventsExchange, delivery.Exchange);
                Assert.Equal(expected.EventId.ToString("D"), delivery.BasicProperties.MessageId);
                Assert.Equal(expected.EventType, delivery.BasicProperties.Type);
                Assert.Equal("application/json", delivery.BasicProperties.ContentType);
                Assert.True(delivery.BasicProperties.Persistent);
                using var document = JsonDocument.Parse(delivery.Body);
                var envelope = document.RootElement;
                using var stored = JsonDocument.Parse(expected.Payload);
                var correlation = stored.RootElement.GetProperty("correlationId").GetGuid();
                Assert.Equal(expected.EventId, envelope.GetProperty("eventId").GetGuid());
                Assert.Equal(expected.EventType, envelope.GetProperty("eventType").GetString());
                Assert.Equal(expected.SchemaVersion, envelope.GetProperty("schemaVersion").GetInt32());
                Assert.Equal(expected.AggregateId, envelope.GetProperty("aggregateId").GetGuid());
                Assert.Equal(expected.CreatedAtUtc, envelope.GetProperty("occurredAt").GetDateTime());
                Assert.Equal(correlation, envelope.GetProperty("correlationId").GetGuid());
                Assert.Equal(correlation.ToString("D"), delivery.BasicProperties.CorrelationId);
                Assert.True(JsonElement.DeepEquals(stored.RootElement, envelope.GetProperty("payload")));
                await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, ct);

                finish.SetResult();
                var published = await WaitForAsync(db, expected.EventId, row => row.PublishedAtUtc is not null, ct);
                Assert.Equal(1, published.AttemptCount);
                Assert.True(published.PublishedAtUtc >= published.CreatedAtUtc);
                Assert.Null(published.LastErrorCode);
                Assert.Null(published.ClaimToken);
                Assert.Null(published.QuarantinedAtUtc);
                Assert.Null(await channel.BasicGetAsync(RabbitMqTopology.AuditQueue, autoAck: false, ct));
            }
            finally
            {
                finish.TrySetResult();
                await host.StopAsync(CancellationToken.None);
            }

            Assert.Equal(1d, metrics.Sum("retailflow.outbox.published"));
            Assert.True(metrics.Last("retailflow.job.duration", ("job", "outbox.dispatch")) >= 0);
        });
    }

    [Fact]
    public Task UnavailableBrokerExhaustsBoundedRetriesWithoutMarkingEventPublished() =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var expected = Assert.Single(await SeedAsync(db, 1, ct));
            using var metrics = new MessagingMetricProbe();
            using var host = CreateHost(db, RefusedEndpoint());
            await host.StartAsync(ct);
            try
            {
                var quarantined = await WaitForAsync(db, expected.EventId, row => row.QuarantinedAtUtc is not null, ct);
                Assert.Equal(2, quarantined.AttemptCount);
                Assert.Equal("broker_unavailable", quarantined.LastErrorCode);
                Assert.Null(quarantined.PublishedAtUtc);
                Assert.Null(quarantined.ClaimedAtUtc);
                Assert.Null(quarantined.ClaimToken);
            }
            finally
            {
                await host.StopAsync(CancellationToken.None);
            }

            Assert.Equal(2d, metrics.Sum("retailflow.outbox.publish.failures", ("reason", "broker_unavailable")));
            Assert.Equal(1d, metrics.Sum("retailflow.messaging.retry.attempts", ("stage", "publish")));
            Assert.Equal(0d, metrics.Sum("retailflow.outbox.published"));
        });

    [Fact]
    [Trait("Category", "RabbitMQ")]
    public async Task MonitorReportsBacklogAndDeadLetterDepthThenClearsResolvedIndicators()
    {
        await using var broker = new RabbitMqTestBroker();
        await broker.StartAsync();
        await database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var events = await SeedAsync(db, 3, ct);
            await MarkPublishedAsync(events[0].EventId);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE retailflow.outbox_events SET quarantined_at = statement_timestamp(), attempt_count = 1, last_error_code = 'broker_nack'
                WHERE event_id = {events[1].EventId}
                """, ct);
            var factory = new ConnectionFactory { Uri = broker.ConnectionUri, AutomaticRecoveryEnabled = false };
            await using var connection = await factory.CreateConnectionAsync(ct);
            await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(true, true), ct);
            await RabbitMqTopology.DeclareAsync(channel, ct);
            await channel.BasicPublishAsync(RabbitMqTopology.DeadLetterExchange, RabbitMqTopology.AuditDeadLetterQueue, mandatory: true,
                new BasicProperties { Persistent = true }, ReadOnlyMemory<byte>.Empty, ct);

            using var metrics = new MessagingMetricProbe();
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:ConnectionString"] = db.Database.GetConnectionString(),
                ["Messaging:ConnectionUri"] = broker.ConnectionUri.AbsoluteUri
            });
            builder.Services.AddRetailFlowWorkerOptions(builder.Configuration);
            builder.Services.AddRetailFlowPersistence();
            MessagingMetrics.AddTo(builder.Services);
            builder.Services.AddHostedService<MessagingMonitor>();
            using var host = builder.Build();
            await host.StartAsync(ct);
            try
            {
                await WaitForMetricsAsync(() => metrics.Last("retailflow.messaging.sample.available", ("source", "postgres")) == 1 &&
                    metrics.Last("retailflow.messaging.sample.available", ("source", "rabbitmq")) == 1 &&
                    metrics.Last("retailflow.job.duration", ("job", "messaging.sample")) >= 0);
                Assert.Equal(2d, metrics.Last("retailflow.outbox.unpublished"));
                Assert.Equal(1d, metrics.Last("retailflow.outbox.pending"));
                Assert.True(metrics.Last("retailflow.job.duration", ("job", "messaging.sample")) >= 0);
                Assert.Equal(1d, metrics.Last("retailflow.outbox.quarantined"));
                Assert.Equal(1d, metrics.Last("retailflow.outbox.backlog.active"));
                Assert.True(metrics.Last("retailflow.outbox.oldest_unpublished.age") >= 120);
                Assert.True(metrics.Last("retailflow.outbox.oldest_pending.age") >= 120);
                Assert.Equal(1d, metrics.Last("retailflow.consumer.dead_letter.ready", ("queue", RabbitMqTopology.AuditDeadLetterQueue)));
                Assert.Equal(0d, metrics.Last("retailflow.consumer.dead_letter.ready", ("queue", RabbitMqTopology.OrderAnalyticsDeadLetterQueue)));

                Assert.NotNull(await channel.BasicGetAsync(RabbitMqTopology.AuditDeadLetterQueue, autoAck: true, ct));
                await MarkPublishedAsync(events[2].EventId);
                await WaitForMetricsAsync(() => metrics.Last("retailflow.outbox.backlog.active") == 0 &&
                    metrics.Last("retailflow.consumer.dead_letter.ready", ("queue", RabbitMqTopology.AuditDeadLetterQueue)) == 0);
                Assert.Equal(1d, metrics.Last("retailflow.outbox.unpublished"));
                Assert.Equal(0d, metrics.Last("retailflow.outbox.pending"));
                Assert.Equal(1d, metrics.Last("retailflow.outbox.quarantined"));
                Assert.Equal(0d, metrics.Last("retailflow.outbox.oldest_pending.age"));
                Assert.True(metrics.Last("retailflow.outbox.oldest_unpublished.age") >= 120);
            }
            finally
            {
                await host.StopAsync(CancellationToken.None);
            }

            Task<int> MarkPublishedAsync(Guid eventId) => db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE retailflow.outbox_events SET published_at = statement_timestamp(), attempt_count = 1 WHERE event_id = {eventId}
                """, ct);

            async Task WaitForMetricsAsync(Func<bool> settled)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(25));
                do
                {
                    metrics.Observe();
                    if (settled())
                    {
                        return;
                    }

                    await Task.Delay(100, deadline.Token);
                }
                while (true);
            }
        });
    }

    [Fact]
    [Trait("Category", "RabbitMQ")]
    public async Task BrokerNackLeavesTheOutboxUnpublishedEvenWhenAnotherQueueAcceptsTheMessage()
    {
        await using var broker = new RabbitMqTestBroker();
        await broker.StartAsync();
        await database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var expected = Assert.Single(await SeedAsync(db, 1, ct));
            await RabbitMqTopology.DeclareAsync(broker.ConnectionUri.AbsoluteUri, ct);
            var factory = new ConnectionFactory { Uri = broker.ConnectionUri, AutomaticRecoveryEnabled = false };
            await using var connection = await factory.CreateConnectionAsync(ct);
            await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(
                publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), ct);
            var limited = await channel.QueueDeclareAsync(queue: "", durable: false, exclusive: true, autoDelete: true,
                arguments: new Dictionary<string, object?> { ["x-queue-type"] = "classic", ["x-max-length"] = 1, ["x-overflow"] = "reject-publish" },
                cancellationToken: ct);
            await channel.BasicPublishAsync("", limited.QueueName, mandatory: true, body: "{}"u8.ToArray(), cancellationToken: ct);
            await channel.QueueBindAsync(limited.QueueName, RabbitMqTopology.EventsExchange, expected.EventType, cancellationToken: ct);

            using var host = CreateHost(db, broker.ConnectionUri, maxAttempts: 1);
            await host.StartAsync(ct);
            try
            {
                var row = await WaitForAsync(db, expected.EventId, candidate => candidate.QuarantinedAtUtc is not null, ct);
                Assert.Equal("broker_nack", row.LastErrorCode);
                Assert.Equal(1, row.AttemptCount);
                Assert.Null(row.PublishedAtUtc);
                Assert.Equal(expected.EventId.ToString("D"), (await ReceiveAuditMessageAsync(channel, ct)).BasicProperties.MessageId);
                Assert.Null(await channel.BasicGetAsync(RabbitMqTopology.AuditQueue, autoAck: true, ct));
            }
            finally
            {
                await host.StopAsync(CancellationToken.None);
            }
        });
    }

    [Theory]
    [InlineData(false, "publish_timeout")]
    [InlineData(true, "publish_unconfirmed")]
    [Trait("Category", "RabbitMQ")]
    public async Task BrokerAcceptanceWithoutObservedConfirmationLeavesTheOutboxUnpublished(bool disconnect, string errorCode)
    {
        await using var broker = new RabbitMqTestBroker();
        await broker.StartAsync();
        await database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var expected = Assert.Single(await SeedAsync(db, 1, ct));
            await using var relay = new RabbitMqConfirmationRelay(broker.ConnectionUri);
            await RabbitMqTopology.DeclareAsync(broker.ConnectionUri.AbsoluteUri, ct);
            var factory = new ConnectionFactory { Uri = broker.ConnectionUri, AutomaticRecoveryEnabled = false };
            await using var connection = await factory.CreateConnectionAsync(ct);
            await using var channel = await connection.CreateChannelAsync(cancellationToken: ct);
            using var host = CreateHost(db, relay.ConnectionUri, services => services.AddScoped<IOutboxPublisher>(provider =>
                new BlockedConfirmationPublisher(provider.GetRequiredService<RabbitMqOutboxPublisher>(), relay)), maxAttempts: 1);
            await host.StartAsync(ct);
            try
            {
                var accepted = await ReceiveAuditMessageAsync(channel, ct);
                Assert.Equal(expected.EventId.ToString("D"), accepted.BasicProperties.MessageId);
                if (disconnect)
                {
                    await relay.DisconnectAsync();
                }

                var row = await WaitForAsync(db, expected.EventId, candidate => candidate.QuarantinedAtUtc is not null, ct);
                Assert.Equal(errorCode, row.LastErrorCode);
                Assert.Null(row.PublishedAtUtc);
                Assert.Equal(1, row.AttemptCount);
            }
            finally
            {
                await relay.DisconnectAsync();
                await host.StopAsync(CancellationToken.None);
            }
        });
    }

    [Fact]
    public Task ShutdownLeavesUnconfirmedBatchRecoverableAndFencesStaleClaims() =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await SeedAsync(db, 2, ct);
            var started = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var host = CreateHost(db, RefusedEndpoint(),
                services => services.AddSingleton<IOutboxPublisher>(new WaitingPublisher(started)));
            await host.StartAsync(ct);
            Guid eventId;
            try
            {
                eventId = await started.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
            finally
            {
                await host.StopAsync(CancellationToken.None);
            }

            var claimed = await db.OutboxEvents.AsNoTracking().SingleAsync(row => row.EventId == eventId, ct);
            var staleToken = Assert.IsType<Guid>(claimed.ClaimToken);
            Assert.Equal(1, claimed.AttemptCount);
            Assert.Null(claimed.PublishedAtUtc);
            Assert.Equal(1, await db.OutboxEvents.CountAsync(row => row.ClaimToken == null && row.AttemptCount == 0, ct));

            var outbox = new PostgresOutboxDispatch(db);
            var nextToken = Guid.NewGuid();
            var other = Assert.Single(await outbox.ClaimAsync(nextToken, 1, 2, TimeSpan.FromMinutes(1), ct));
            Assert.NotEqual(eventId, other.EventId);
            await ExpireClaimAsync(db, eventId, ct);
            var recovered = Assert.Single(await outbox.ClaimAsync(nextToken, 1, 2, TimeSpan.FromMinutes(1), ct));
            Assert.Equal(eventId, recovered.EventId);
            Assert.Equal(2, recovered.AttemptCount);
            Assert.Equal(0, await outbox.MarkPublishedAsync(eventId, staleToken, ct));
            Assert.Equal(0, await outbox.MarkFailedAsync(eventId, staleToken, "late_failure", true, TimeSpan.Zero, ct));
            Assert.Equal(0, await outbox.ReleaseUnattemptedAsync(staleToken, [eventId], TimeSpan.Zero, ct));
            Assert.Equal(0, await outbox.RenewClaimAsync(eventId, staleToken, TimeSpan.FromMinutes(1), ct));
            Assert.Equal(1, await outbox.MarkFailedAsync(eventId, nextToken, "broker_nack", false, TimeSpan.FromSeconds(30), ct));
            var requeued = await db.OutboxEvents.AsNoTracking().SingleAsync(row => row.EventId == eventId, ct);
            Assert.Equal(2, requeued.AttemptCount);
            Assert.Equal("broker_nack", requeued.LastErrorCode);
            Assert.Null(requeued.ClaimToken);
            Assert.Null(requeued.QuarantinedAtUtc);
            Assert.Null(requeued.PublishedAtUtc);
            Assert.Empty(await outbox.ClaimAsync(Guid.NewGuid(), 2, 2, TimeSpan.FromMinutes(1), ct));
        });

    [Fact]
    public Task ConcurrentClaimantsSkipLockedRowsAndReceiveDisjointBatches() =>
        database.RunAsync(async (options, ct) =>
        {
            const int workers = 4;
            const int batchSize = 4;
            var lease = TimeSpan.FromMinutes(1);
            await using var db = new RetailFlowDbContext(options);
            var events = await SeedAsync(db, workers * batchSize + 1, ct);
            var lockedEvent = events[0].EventId;
            await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
            await connection.OpenAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            await LockOutboxRowAsync(connection, transaction, lockedEvent, ct);

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var claims = Enumerable.Range(0, workers).Select(async _ =>
            {
                var token = Guid.NewGuid();
                await using var contender = new RetailFlowDbContext(options);
                await start.Task.WaitAsync(ct);
                var rows = await new PostgresOutboxDispatch(contender).ClaimAsync(token, batchSize, 3, lease, ct);
                return (token, rows);
            }).ToArray();
            start.SetResult();
            var batches = await Task.WhenAll(claims).WaitAsync(TimeSpan.FromSeconds(4), ct);
            var assigned = batches.SelectMany(batch => batch.rows.Select(row => (row.EventId, batch.token))).ToArray();
            Assert.All(batches, batch => Assert.Equal(batchSize, batch.rows.Count));
            Assert.Equal(workers * batchSize, assigned.Select(row => row.EventId).Distinct().Count());
            Assert.DoesNotContain(assigned, row => row.EventId == lockedEvent);
            var snapshots = await db.OutboxEvents.AsNoTracking().ToDictionaryAsync(row => row.EventId, ct);
            Assert.All(assigned, row =>
            {
                Assert.Equal(row.token, snapshots[row.EventId].ClaimToken);
                Assert.Equal(1, snapshots[row.EventId].AttemptCount);
            });
            Assert.Equal(0, snapshots[lockedEvent].AttemptCount);
            await transaction.CommitAsync(ct);

            var dispatcher = new PostgresOutboxDispatch(db);
            var last = Assert.Single(await dispatcher.ClaimAsync(Guid.NewGuid(), batchSize, 3, lease, ct));
            Assert.Equal(lockedEvent, last.EventId);
            Assert.Empty(await dispatcher.ClaimAsync(Guid.NewGuid(), batchSize, 3, lease, ct));
        });

    [Fact]
    public Task ASettlementWaitingOnARowLockCannotUseAClaimThatExpiresWhileItWaits() =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var pending = Assert.Single(await SeedAsync(db, 1, ct));
            await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
            await connection.OpenAsync(ct);
            var dispatcher = new PostgresOutboxDispatch(db);
            var token = Guid.NewGuid();
            Assert.Single(await dispatcher.ClaimAsync(token, 1, 2, TimeSpan.FromSeconds(4), ct));
            await using var transaction = await connection.BeginTransactionAsync(ct);
            await LockOutboxRowAsync(connection, transaction, pending.EventId, ct);

            var settlement = dispatcher.MarkPublishedAsync(pending.EventId, token, ct);
            await using var observer = new RetailFlowDbContext(options);
            try
            {
                await PostgreSqlTestDatabase.WaitForBlockedStatementsAsync(observer, "published_at = greatest", ct);
                await using var wait = new NpgsqlCommand("""
                    SELECT pg_sleep(greatest(0, extract(epoch FROM dispatch_after_at - clock_timestamp())) + 0.05)
                    FROM retailflow.outbox_events WHERE event_id = $1
                    """, connection, transaction);
                wait.Parameters.AddWithValue(pending.EventId);
                await wait.ExecuteNonQueryAsync(ct);
            }
            finally
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }

            Assert.Equal(0, await settlement);
            Assert.Equal(0, await dispatcher.RenewClaimAsync(pending.EventId, token, TimeSpan.FromMinutes(1), ct));
            Assert.Equal(0, await dispatcher.MarkFailedAsync(pending.EventId, token, "late_failure", true, TimeSpan.Zero, ct));
            Assert.Equal(0, await dispatcher.ReleaseUnattemptedAsync(token, [pending.EventId], TimeSpan.Zero, ct));
            var retryToken = Guid.NewGuid();
            var reattempt = Assert.Single(await dispatcher.ClaimAsync(retryToken, 1, 2, TimeSpan.FromMinutes(1), ct));
            Assert.Equal(pending.EventId, reattempt.EventId);
            Assert.Equal(2, reattempt.AttemptCount);
            Assert.Equal(1, await dispatcher.RenewClaimAsync(pending.EventId, retryToken, TimeSpan.FromMinutes(2), ct));
            Assert.Equal(1, await dispatcher.MarkPublishedAsync(pending.EventId, retryToken, ct));
        });

    [Fact]
    [Trait("Category", "RabbitMQ")]
    public async Task TwoWorkersShareTheBacklogAndRepublishTheSameMessageIdAfterAnInterruptedConfirmation()
    {
        await using var broker = new RabbitMqTestBroker();
        await broker.StartAsync();
        await database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var events = await SeedAsync(db, 2, ct);
            var interrupted = events[0];
            var independent = events[1];
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE retailflow.outbox_events SET dispatch_after_at = occurred_at + interval '1 second'
                WHERE event_id = {independent.EventId}
                """, ct);
            var confirmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var first = CreateHost(db, broker.ConnectionUri, services => services.AddScoped<IOutboxPublisher>(provider =>
                new GatedPublisher(provider.GetRequiredService<RabbitMqOutboxPublisher>(), confirmed, finish)));
            using var second = CreateHost(db, broker.ConnectionUri);
            await first.StartAsync(ct);
            try
            {
                await confirmed.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
                var original = await db.OutboxEvents.AsNoTracking().SingleAsync(row => row.EventId == interrupted.EventId, ct);
                Assert.NotNull(original.ClaimToken);
                await second.StartAsync(ct);
                var witness = await WaitForAsync(db, independent.EventId, row => row.PublishedAtUtc is not null, ct);
                Assert.Equal(1, witness.AttemptCount);
                var active = await db.OutboxEvents.AsNoTracking().SingleAsync(row => row.EventId == interrupted.EventId, ct);
                Assert.Equal(original.ClaimToken, active.ClaimToken);
                Assert.Equal(1, active.AttemptCount);
                Assert.Null(active.PublishedAtUtc);

                await first.StopAsync(ct);
                await ExpireClaimAsync(db, interrupted.EventId, ct);
                var retried = await WaitForAsync(db, interrupted.EventId, row => row.PublishedAtUtc is not null, ct);
                Assert.Equal(2, retried.AttemptCount);
                Assert.Null(retried.ClaimToken);

                var factory = new ConnectionFactory { Uri = broker.ConnectionUri, AutomaticRecoveryEnabled = false };
                await using var connection = await factory.CreateConnectionAsync(ct);
                await using var channel = await connection.CreateChannelAsync(cancellationToken: ct);
                var duplicates = new List<byte[]>();
                var otherMessages = 0;
                for (var index = 0; index < 3; index++)
                {
                    var delivered = Assert.IsType<BasicGetResult>(await channel.BasicGetAsync(RabbitMqTopology.AuditQueue, autoAck: false, ct));
                    if (delivered.BasicProperties.MessageId == interrupted.EventId.ToString("D"))
                    {
                        duplicates.Add(delivered.Body.ToArray());
                    }
                    else
                    {
                        Assert.Equal(independent.EventId.ToString("D"), delivered.BasicProperties.MessageId);
                        otherMessages++;
                    }

                    await channel.BasicAckAsync(delivered.DeliveryTag, multiple: false, ct);
                }

                Assert.Equal(2, duplicates.Count);
                Assert.Equal(duplicates[0], duplicates[1]);
                Assert.Equal(1, otherMessages);
                Assert.Null(await channel.BasicGetAsync(RabbitMqTopology.AuditQueue, autoAck: false, ct));
            }
            finally
            {
                await first.StopAsync(CancellationToken.None);
                await second.StopAsync(CancellationToken.None);
            }
        });
    }

    private static async Task LockOutboxRowAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid eventId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT event_id FROM retailflow.outbox_events WHERE event_id = $1 FOR UPDATE",
            connection, transaction);
        command.Parameters.AddWithValue(eventId);
        Assert.Equal(eventId, await command.ExecuteScalarAsync(ct));
    }

    private static Task<int> ExpireClaimAsync(RetailFlowDbContext db, Guid eventId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE retailflow.outbox_events SET claimed_at = occurred_at, dispatch_after_at = occurred_at + interval '1 second'
            WHERE event_id = {eventId}
            """, ct);

    private static IHost CreateHost(RetailFlowDbContext db, Uri broker, Action<IServiceCollection>? configure = null, int maxAttempts = 2)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = db.Database.GetConnectionString(),
            ["Messaging:ConnectionUri"] = broker.AbsoluteUri,
            ["Operations:OutboxBatchSize"] = "1",
            ["Operations:OutboxMaxAttempts"] = maxAttempts.ToString(System.Globalization.CultureInfo.InvariantCulture)
        });
        builder.Services.AddRetailFlowWorkerOptions(builder.Configuration);
        MessagingMetrics.AddTo(builder.Services);
        builder.Services.AddRetailFlowPersistence();
        builder.Services.AddScoped<RabbitMqOutboxPublisher>();
        builder.Services.AddScoped<IOutboxPublisher, RabbitMqOutboxPublisher>();
        builder.Services.AddHostedService<OutboxWorker>();
        configure?.Invoke(builder.Services);
        return builder.Build();
    }

    private static async Task<OutboxEvent[]> SeedAsync(RetailFlowDbContext db, int count, CancellationToken ct)
    {
        await db.Database.MigrateAsync(ct);
        var occurred = new DateTime(2026, 1, 1, 14, 0, 0, DateTimeKind.Utc);
        var store = new Store(Guid.NewGuid(), "OUTBOX-TEST", "Fixture Shop", "Test City", null, "US", occurred);
        db.Stores.Add(store);
        var events = new OutboxEvent[count];
        for (var index = 0; index < events.Length; index++)
        {
            var payload = new InventoryAdjusted(Guid.NewGuid(), store.Id, Guid.NewGuid(), "receipt", 2, Guid.NewGuid(), Guid.NewGuid());
            events[index] = new OutboxEvent
            {
                EventId = Guid.NewGuid(),
                AggregateId = store.Id,
                StoreId = store.Id,
                EventType = InventoryAdjusted.EventType,
                SchemaVersion = InventoryAdjusted.SchemaVersion,
                Payload = JsonSerializer.Serialize(payload, IntegrationEventJsonContext.Default.InventoryAdjusted),
                CreatedAtUtc = occurred,
                DispatchAfterAtUtc = occurred
            };
        }

        db.OutboxEvents.AddRange(events);
        await db.SaveChangesAsync(ct);
        return events;
    }

    private static async Task<OutboxEvent> WaitForAsync(RetailFlowDbContext db, Guid id, Func<OutboxEvent, bool> settled, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        while (true)
        {
            var row = await db.OutboxEvents.AsNoTracking().SingleAsync(row => row.EventId == id, timeout.Token);
            if (settled(row))
            {
                return row;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
        }
    }

    private static async Task<BasicGetResult> ReceiveAuditMessageAsync(IChannel channel, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            var delivery = await channel.BasicGetAsync(RabbitMqTopology.AuditQueue, autoAck: true, timeout.Token);
            if (delivery is not null)
            {
                return delivery;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), timeout.Token);
        }
    }

    private static Uri RefusedEndpoint()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return new Uri($"amqp://retailflow_tests:fixture-password@127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/retailflow_test_outage");
    }

    private sealed class GatedPublisher(RabbitMqOutboxPublisher publisher, TaskCompletionSource confirmed, TaskCompletionSource finish)
        : IOutboxPublisher
    {
        public async Task<OutboxPublishOutcome> PublishConfirmedAsync(IntegrationEventEnvelope message, CancellationToken cancellationToken)
        {
            var outcome = await publisher.PublishConfirmedAsync(message, cancellationToken);
            if (outcome != OutboxPublishOutcome.Confirmed)
            {
                return outcome;
            }

            confirmed.TrySetResult();
            await finish.Task.WaitAsync(cancellationToken);
            return outcome;
        }
    }

    private sealed class WaitingPublisher(TaskCompletionSource<Guid> started) : IOutboxPublisher
    {
        public async Task<OutboxPublishOutcome> PublishConfirmedAsync(IntegrationEventEnvelope message, CancellationToken cancellationToken)
        {
            started.TrySetResult(message.EventId);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return OutboxPublishOutcome.Unconfirmed;
        }
    }

    private sealed class BlockedConfirmationPublisher(RabbitMqOutboxPublisher publisher, RabbitMqConfirmationRelay relay) : IOutboxPublisher
    {
        public async Task<OutboxPublishOutcome> PublishConfirmedAsync(IntegrationEventEnvelope message, CancellationToken cancellationToken)
        {
            // A mandatory return verifies the channel works before any broker replies are withheld.
            var probe = message with { EventId = Guid.NewGuid(), EventType = "outbox.unbound-test-probe" };
            Assert.Equal(OutboxPublishOutcome.Returned, await publisher.PublishConfirmedAsync(probe, cancellationToken));
            relay.BlockBrokerReplies();
            return await publisher.PublishConfirmedAsync(message, cancellationToken);
        }
    }
}
