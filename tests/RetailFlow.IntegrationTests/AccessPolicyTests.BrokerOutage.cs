using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Orders;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Messaging;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Infrastructure.Persistence.Entities;
using RetailFlow.Worker;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Fact]
    [Trait("Category", "RabbitMQ")]
    public async Task OrderCommitsWhileRabbitMqIsStoppedAndBothConsumersRecover()
    {
        await using var broker = new RabbitMqTestBroker();
        await broker.StartAsync();
        var apiLogs = new OperationalCapture();
        var workerLogs = new OperationalCapture();
        await RunAsync(async (db, api, ct) =>
        {
            var stopwatch = Stopwatch.StartNew();
            var (storeId, subject) = await SeedOrderCreationAsync(db, ct);
            var connection = new ConnectionFactory
            {
                Uri = broker.ConnectionUri,
                AutomaticRecoveryEnabled = false,
                RequestedConnectionTimeout = TimeSpan.FromSeconds(3)
            };
            await RabbitMqTopology.DeclareAsync(broker.ConnectionUri.AbsoluteUri, ct);
            using var worker = CreateBrokerOutageWorker(db, broker.ConnectionUri, workerLogs);
            await worker.StartAsync(ct);
            var restoreBroker = false;
            try
            {
                var ready = await WaitForBrokerOutagePhaseAsync("initial subscriptions", ReadSubscriptionsAsync,
                    counts => counts.Audit == 1 && counts.Analytics == 1, ct);
                Record("broker_ready", new
                {
                    auditConsumers = ready.Audit,
                    analyticsConsumers = ready.Analytics,
                    orders = await db.Orders.CountAsync(ct),
                    outboxEvents = await db.OutboxEvents.CountAsync(ct)
                });

                restoreBroker = true;
                await broker.SetApplicationRunningAsync(false, ct);
                var unreachable = await Assert.ThrowsAsync<BrokerUnreachableException>(async () =>
                {
                    await using var unexpected = await connection.CreateConnectionAsync(ct);
                });
                Record("broker_stopped", new { failure = unreachable.GetType().Name, cause = unreachable.GetBaseException().GetType().Name });

                const string idempotencyKey = "broker-outage-order";
                var token = api.Token(subject);
                using var response = await SubmitOrderAsync(api, storeId, token, ct, key: idempotencyKey);
                var orderResponseAt = stopwatch.Elapsed;
                Record("order_http_response", new { status = (int)response.StatusCode, location = response.Headers.Location?.OriginalString });
                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                var orderId = body.RootElement.GetProperty("id").GetGuid();
                var order = await db.Orders.AsNoTracking().SingleAsync(ct);
                var message = await db.OutboxEvents.AsNoTracking().SingleAsync(ct);
                var correlationId = Guid.Parse(Assert.Single(response.Headers.GetValues("X-Correlation-ID")));
                var reservations = await db.StockReservations.AsNoTracking().OrderBy(row => row.ProductId)
                    .Select(row => new { row.OrderId, row.Quantity, row.State }).ToListAsync(ct);
                var receiptsWhileStopped = await db.ProcessedMessages.CountAsync(ct);
                var projectionsWhileStopped = await db.OrderAnalytics.CountAsync(ct);
                Record("committed_while_stopped", new
                {
                    orderId = order.Id,
                    storeId = order.StoreId,
                    status = order.Status.ToString(),
                    order.TotalAmount,
                    reservations = reservations.Select(row => new { row.Quantity, state = row.State.ToString() }),
                    eventId = message.EventId,
                    message.EventType,
                    correlationId,
                    message.CreatedAtUtc,
                    message.PublishedAtUtc,
                    message.AttemptCount,
                    receipts = receiptsWhileStopped,
                    projections = projectionsWhileStopped
                });
                Assert.Equal(orderId, order.Id);
                Assert.Equal(OrderStatus.Reserved, order.Status);
                Assert.Equal(18.75m, order.TotalAmount);
                Assert.Equal((orderId, storeId, OrderReserved.EventType), (message.OrderId, message.StoreId, message.EventType));
                using var payload = JsonDocument.Parse(message.Payload);
                Assert.Equal(correlationId, payload.RootElement.GetProperty("correlationId").GetGuid());
                Assert.Equal(new[] { 2, 3 }, reservations.Select(row => row.Quantity));
                Assert.All(reservations, row => Assert.Equal((orderId, StockReservationState.Active), (row.OrderId, row.State)));
                Assert.Null(message.PublishedAtUtc);
                Assert.Equal(0, receiptsWhileStopped);
                Assert.Equal(0, projectionsWhileStopped);

                var failure = await WaitForBrokerOutagePhaseAsync("outbox failure recorded", ReadOutboxAsync,
                    row => row.LastErrorCode == "broker_unavailable" && row.ClaimToken is null, ct);
                Record("outbox_waiting_for_retry", OutboxState(failure));
                Assert.True(failure.AttemptCount >= 1);
                Assert.Null(failure.PublishedAtUtc);
                Assert.Null(failure.QuarantinedAtUtc);

                await broker.SetApplicationRunningAsync(true, ct);
                restoreBroker = false;
                TimeSpan brokerReadyAt;
                await using (var recoveredConnection = await connection.CreateConnectionAsync(ct))
                {
                    brokerReadyAt = stopwatch.Elapsed;
                    Record("broker_restarted", new { amqpOpen = recoveredConnection.IsOpen });
                    Assert.True(recoveredConnection.IsOpen);
                }

                var outageProjection = await WaitForBrokerOutagePhaseAsync("reservation projection", ReadProjectionAsync,
                    row => row?.LastEventId == message.EventId, ct);
                var reservationVisibleAt = stopwatch.Elapsed;
                Record("outage_projection_visible", new
                {
                    eventId = message.EventId,
                    afterOrderResponseMs = (reservationVisibleAt - orderResponseAt).TotalMilliseconds,
                    afterBrokerReadyMs = (reservationVisibleAt - brokerReadyAt).TotalMilliseconds
                });

                var published = await WaitForBrokerOutagePhaseAsync("confirmed publication", ReadOutboxAsync,
                    row => row.PublishedAtUtc is not null, ct);
                Record("outbox_published", OutboxState(published));
                Assert.True(published.AttemptCount > failure.AttemptCount);
                Assert.Null(published.LastErrorCode);
                Assert.Null(published.QuarantinedAtUtc);
                Assert.Null(published.ClaimToken);

                var receipts = await WaitForBrokerOutagePhaseAsync("both consumer receipts",
                    token => db.ProcessedMessages.AsNoTracking().Where(row => row.EventId == message.EventId)
                        .OrderBy(row => row.ConsumerName).ToListAsync(token), rows => rows.Count == 2, ct);
                var projection = Assert.IsType<OrderAnalyticsRow>(outageProjection);
                var recovered = await ReadSubscriptionsAsync(ct);
                Record("consumers_recovered", new
                {
                    eventId = message.EventId,
                    receipts = receipts.Select(row => new { row.ConsumerName, row.EventType, row.ProcessedAtUtc, row.ResultCode }),
                    projectionOrderId = projection.OrderId,
                    projectionEventId = projection.LastEventId,
                    projectionStatus = projection.Status.ToString(),
                    projection.CompletedSalesAmount,
                    auditConsumers = recovered.Audit,
                    analyticsConsumers = recovered.Analytics,
                    auditReady = recovered.AuditReady,
                    analyticsReady = recovered.AnalyticsReady
                });
                Assert.Equal(new[] { OrderAnalyticsEventHandler.ConsumerName, ProcessedAuditEventHandler.ConsumerName },
                    receipts.Select(row => row.ConsumerName));
                Assert.All(receipts, receipt => Assert.Equal(OrderReserved.EventType, receipt.EventType));
                Assert.Contains(apiLogs.Records, row => row.GetProperty("Event").GetString() == "RequestCompleted" &&
                    row.GetProperty("CorrelationId").GetGuid() == correlationId && row.GetProperty("StatusCode").GetInt32() == 201);
                // Receipts can be committed slightly before BasicAckAsync returns.
                await WaitForBrokerOutagePhaseAsync("correlated dispatch and acknowledgements",
                    _ => Task.FromResult(workerLogs.Records.Where(row =>
                        row.TryGetProperty("CorrelationId", out var correlation) && correlation.GetGuid() == correlationId &&
                        row.TryGetProperty("EventId", out var id) && id.GetGuid() == message.EventId).ToArray()),
                    rows => rows.Any(row => row.GetProperty("Event").GetString() == "Published") &&
                        rows.Where(row => row.GetProperty("Event").GetString() == "AcknowledgementSent")
                            .Select(row => row.GetProperty("Queue").GetString()).Distinct().Count() == 2, ct);
                apiLogs.AssertAbsent(token, subject, idempotencyKey);
                workerLogs.AssertAbsent(token, subject, idempotencyKey, broker.ConnectionUri.AbsoluteUri);
                Assert.Equal((orderId, message.EventId, OrderStatus.Reserved, 0m),
                    (projection.OrderId, projection.LastEventId, projection.Status, projection.CompletedSalesAmount));
                Assert.Equal((1u, 1u), (recovered.Audit, recovered.Analytics));
                Assert.Equal((0u, 0u), (recovered.AuditReady, recovered.AnalyticsReady));
                Assert.Equal(1, await db.Orders.CountAsync(ct));
                Assert.Equal(1, await db.OutboxEvents.CountAsync(ct));

                using var confirm = await api.SendAsync(HttpMethod.Post, ConfirmRoute(orderId), token, ct);
                var confirmResponseAt = stopwatch.Elapsed;
                Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
                var confirmedOrder = await db.Orders.AsNoTracking().SingleAsync(row => row.Id == orderId, ct);
                var confirmedEventId = await db.OutboxEvents.Where(row => row.OrderId == orderId && row.EventType == OrderConfirmed.EventType)
                    .Select(row => row.EventId).SingleAsync(ct);
                var confirmedProjection = Assert.IsType<OrderAnalyticsRow>(await WaitForBrokerOutagePhaseAsync("confirmation projection",
                    ReadProjectionAsync, row => row?.LastEventId == confirmedEventId, ct));
                Record("healthy_projection_visible", new
                {
                    eventId = confirmedEventId,
                    afterConfirmationResponseMs = (stopwatch.Elapsed - confirmResponseAt).TotalMilliseconds
                });
                Assert.Equal(OrderStatus.Confirmed, confirmedOrder.Status);
                Assert.Equal((confirmedOrder.StoreId, confirmedOrder.Status, confirmedOrder.ClosedAtUtc, confirmedOrder.Items.Sum(item => item.LineTotal)),
                    (confirmedProjection.StoreId, confirmedProjection.Status, (DateTime?)confirmedProjection.StateChangedAtUtc,
                        confirmedProjection.CompletedSalesAmount));

                Task<OutboxEvent> ReadOutboxAsync(CancellationToken cancellationToken) =>
                    db.OutboxEvents.AsNoTracking().SingleAsync(row => row.EventId == message.EventId, cancellationToken);

                Task<OrderAnalyticsRow?> ReadProjectionAsync(CancellationToken cancellationToken) =>
                    db.OrderAnalytics.AsNoTracking().SingleOrDefaultAsync(row => row.OrderId == orderId, cancellationToken);
            }
            finally
            {
                await worker.StopAsync(CancellationToken.None);
                if (restoreBroker)
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                    try
                    {
                        await broker.SetApplicationRunningAsync(true, cleanup.Token);
                    }
                    catch (Exception error)
                    {
                        Record("broker_cleanup_failed", new { failure = error.GetType().Name });
                    }
                }
            }

            async Task<(uint Audit, uint Analytics, uint AuditReady, uint AnalyticsReady)> ReadSubscriptionsAsync(CancellationToken token)
            {
                await using var probe = await connection.CreateConnectionAsync(token);
                await using var channel = await probe.CreateChannelAsync(cancellationToken: token);
                var audit = await channel.QueueDeclarePassiveAsync(RabbitMqTopology.AuditQueue, token);
                var analytics = await channel.QueueDeclarePassiveAsync(RabbitMqTopology.OrderAnalyticsQueue, token);
                return (audit.ConsumerCount, analytics.ConsumerCount, audit.MessageCount, analytics.MessageCount);
            }

            void Record<T>(string stage, T state) =>
                output.WriteLine(JsonSerializer.Serialize(new { stage, observedAtUtc = DateTime.UtcNow, elapsedMs = stopwatch.ElapsedMilliseconds, state }));
        }, testTimeout: TimeSpan.FromSeconds(120), configureServices: services =>
        {
            services.AddLogging(logging => logging.AddProvider(apiLogs));
            services.Configure<KeyManagementOptions>(options => options.XmlRepository = new OutageTestKeyRepository());
        });
    }

    private static object OutboxState(OutboxEvent row) => new
    {
        row.EventId,
        row.EventType,
        row.AttemptCount,
        row.PublishedAtUtc,
        row.DispatchAfterAtUtc,
        row.QuarantinedAtUtc,
        row.LastErrorCode,
        hasClaim = row.ClaimToken is not null
    };

    private static async Task<T> WaitForBrokerOutagePhaseAsync<T>(string phase, Func<CancellationToken, Task<T>> read,
        Predicate<T> completed, CancellationToken cancellationToken, TimeSpan? limit = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit ?? TimeSpan.FromSeconds(25));
        try
        {
            while (true)
            {
                var state = await read(timeout.Token);
                if (completed(state))
                {
                    return state;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
            }
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out waiting for {phase}.", error);
        }
    }

    private static IHost CreateBrokerOutageWorker(RetailFlowDbContext db, Uri broker, OperationalCapture? logs = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = db.Database.GetConnectionString(),
            ["Messaging:ConnectionUri"] = broker.AbsoluteUri,
            ["Messaging:ConsumerPrefetch"] = "1"
        });
        builder.Services.AddRetailFlowWorkerOptions(builder.Configuration);
        if (logs is not null)
        {
            builder.Logging.AddProvider(logs);
        }
        MessagingMetrics.AddTo(builder.Services);
        builder.Services.AddRetailFlowPersistence();
        builder.Services.AddHostedService<RabbitMqTopologyStartup>();
        builder.Services.AddScoped<IOutboxPublisher, RabbitMqOutboxPublisher>();
        builder.Services.AddHostedService<OutboxWorker>();
        builder.Services.AddScoped<IAuditEventHandler, ProcessedAuditEventHandler>();
        builder.Services.AddHostedService<RabbitMqAuditConsumer>();
        builder.Services.AddScoped<OrderAnalyticsEventHandler>();
        builder.Services.AddHostedService<RabbitMqOrderAnalyticsConsumer>();
        return builder.Build();
    }

    private sealed class OutageTestKeyRepository : IXmlRepository
    {
        private readonly ConcurrentQueue<XElement> elements = new();

        public IReadOnlyCollection<XElement> GetAllElements() => elements.Select(element => new XElement(element)).ToArray();

        public void StoreElement(XElement element, string friendlyName) => elements.Enqueue(new XElement(element));
    }
}
