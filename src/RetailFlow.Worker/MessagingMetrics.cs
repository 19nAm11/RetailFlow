using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using RetailFlow.Infrastructure.Messaging;
using RetailFlow.Infrastructure.Persistence;

namespace RetailFlow.Worker;

public sealed class MessagingMetrics
{
    public const string MeterName = "RetailFlow.Messaging";
    internal const int BacklogAgeThresholdSeconds = 120;

    private readonly Histogram<double> _jobDuration;
    private readonly Counter<long> _published;
    private readonly Counter<long> _publishFailures;
    private readonly Counter<long> _consumerFailures;
    private readonly Counter<long> _retryAttempts;
    private OutboxBacklog? _outbox;
    private DeadLetterDepth? _deadLetters;

    public MessagingMetrics(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create(MeterName);
        _jobDuration = meter.CreateHistogram<double>("retailflow.job.duration", "s", "Elapsed time for one Worker batch or sample, excluding idle delay.");
        _published = meter.CreateCounter<long>("retailflow.outbox.published", "{event}", "Confirmed and settled outbox events.");
        _publishFailures = meter.CreateCounter<long>("retailflow.outbox.publish.failures", "{failure}", "Outbox dispatch failures by reason.");
        _consumerFailures = meter.CreateCounter<long>("retailflow.consumer.failures", "{failure}", "Consumer delivery or transport failures by queue and reason.");
        _retryAttempts = meter.CreateCounter<long>("retailflow.messaging.retry.attempts", "{retry}", "Publish retries started and consumer requeues issued.");

        meter.CreateObservableGauge("retailflow.outbox.unpublished", () => ObserveOutbox(snapshot => snapshot.Unpublished), "{event}");
        meter.CreateObservableGauge("retailflow.outbox.pending", () => ObserveOutbox(snapshot => snapshot.Unpublished - snapshot.Quarantined), "{event}");
        meter.CreateObservableGauge("retailflow.outbox.quarantined", () => ObserveOutbox(snapshot => snapshot.Quarantined), "{event}");
        meter.CreateObservableGauge("retailflow.outbox.oldest_unpublished.age", () => ObserveOutbox(snapshot => snapshot.OldestUnpublishedSeconds), "s");
        meter.CreateObservableGauge("retailflow.outbox.oldest_pending.age", () => ObserveOutbox(snapshot => snapshot.OldestPendingSeconds), "s");
        meter.CreateObservableGauge("retailflow.outbox.backlog.active", () => ObserveOutbox(snapshot => IsBacklogged(snapshot) ? 1L : 0L));
        meter.CreateObservableGauge("retailflow.consumer.dead_letter.ready", ObserveDeadLetters, "{message}");
        meter.CreateObservableGauge("retailflow.messaging.sample.available", ObserveAvailability);
    }

    public static void AddTo(IServiceCollection services)
    {
        services.AddMetrics();
        services.TryAddSingleton<MessagingMetrics>();
    }

    internal void RecordJob(string job, long started) => _jobDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds,
        new KeyValuePair<string, object?>("job", job));

    internal void Published() => _published.Add(1);

    internal void PublishFailed(string reason) => _publishFailures.Add(1, new KeyValuePair<string, object?>("reason", reason));

    internal void ConsumerFailed(string queue, string reason) => _consumerFailures.Add(1,
        new KeyValuePair<string, object?>("queue", queue), new KeyValuePair<string, object?>("reason", reason));

    internal void PublishRetried() => _retryAttempts.Add(1, new KeyValuePair<string, object?>("stage", "publish"));

    internal void ConsumerRetried(string queue) => _retryAttempts.Add(1,
        new KeyValuePair<string, object?>("stage", "consume"), new KeyValuePair<string, object?>("queue", queue));

    internal OutboxBacklog? Outbox
    {
        set => Volatile.Write(ref _outbox, value);
    }

    internal DeadLetterDepth? DeadLetters
    {
        set => Volatile.Write(ref _deadLetters, value);
    }

    internal static bool IsBacklogged(OutboxBacklog snapshot) => snapshot.OldestPendingSeconds >= BacklogAgeThresholdSeconds;

    private IEnumerable<Measurement<T>> ObserveOutbox<T>(Func<OutboxBacklog, T> read) where T : struct =>
        Volatile.Read(ref _outbox) is { } snapshot ? [new Measurement<T>(read(snapshot))] : [];

    private IEnumerable<Measurement<long>> ObserveDeadLetters() => Volatile.Read(ref _deadLetters) is { } snapshot
        ? [QueueDepth(RabbitMqTopology.AuditDeadLetterQueue, snapshot.Audit), QueueDepth(RabbitMqTopology.OrderAnalyticsDeadLetterQueue, snapshot.Analytics)]
        : [];

    private IEnumerable<Measurement<long>> ObserveAvailability() =>
    [
        new(Volatile.Read(ref _outbox) is null ? 0L : 1L, new KeyValuePair<string, object?>("source", "postgres")),
        new(Volatile.Read(ref _deadLetters) is null ? 0L : 1L, new KeyValuePair<string, object?>("source", "rabbitmq"))
    ];

    private static Measurement<long> QueueDepth(string queue, long depth) => new(depth, new KeyValuePair<string, object?>("queue", queue));

    internal sealed record DeadLetterDepth(long Audit, long Analytics);
}
