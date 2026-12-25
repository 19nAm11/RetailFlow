using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Configuration;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Trace;
using RetailFlow.Infrastructure.Messaging;

namespace RetailFlow.Infrastructure.Observability;

public sealed class OperationalTracing : IDisposable
{
    public const string SourceName = "RetailFlow";
    private static readonly ActivitySource Source = new(SourceName);
    private readonly TracerProvider provider;
    private readonly ActivityListener postgres;

    public OperationalTracing(LogIdentity identity, Action<TracerProviderBuilder> configure)
    {
        // Only our explicitly constructed spans can reach the exporter. Framework and driver spans
        // can include URLs, query text, exception events, server addresses and other private data.
        var builder = Sdk.CreateTracerProviderBuilder()
            .SetResourceBuilder(TelemetryExport.Resource(identity))
            .AddSource(SourceName);
        configure(builder);
        provider = builder.Build();

        // Mirror only driver timing and failure status, including commands outside EF (outbox claims).
        postgres = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = static (ref ActivityCreationOptions<ActivityContext> options) =>
                options.Parent.TraceFlags.HasFlag(ActivityTraceFlags.Recorded)
                    ? ActivitySamplingResult.AllData : ActivitySamplingResult.None,
            ActivityStopped = RecordDatabaseCall
        };
        ActivitySource.AddActivityListener(postgres);
    }

    public static OperationalTracing? Start(IConfiguration configuration, LogService service, string environment)
    {
        var endpoint = TelemetryExport.Endpoint(configuration, "OTEL_EXPORTER_OTLP_TRACES_ENDPOINT");
        if (endpoint is null)
        {
            return null;
        }

        return new OperationalTracing(new LogIdentity(service, environment), builder =>
            builder.AddOtlpExporter(options =>
            {
                options.Protocol = OtlpExportProtocol.HttpProtobuf;
                options.Endpoint = endpoint;
            }));
    }

    private static void RecordDatabaseCall(Activity command)
    {
        if (command.Parent is not { } parent || command.Kind != ActivityKind.Client)
        {
            return;
        }

        using var span = Source.StartActivity("postgresql.query", ActivityKind.Client, parent.Context,
            tags: null, links: null, startTime: command.StartTimeUtc);
        Safe(span)?.SetTag("db.system.name", "postgresql");
        span?.SetEndTime(command.StartTimeUtc + command.Duration);
        if (command.Status == ActivityStatusCode.Error)
        {
            span?.SetStatus(ActivityStatusCode.Error);
        }
    }

    private static Activity? Safe(Activity? span)
    {
        // Null can fall back to an ambient parent's vendor state on a local child.
        if (!string.IsNullOrEmpty(span?.TraceStateString))
        {
            span.TraceStateString = string.Empty;
        }
        return span;
    }

    public static bool Enabled => Source.HasListeners();

    public static Activity? Request(string? traceParent = null) =>
        Safe(Source.StartActivity("http.request", ActivityKind.Server, ParseParent(traceParent)));

    public static Activity? StartJob(string name) => Safe(Source.StartActivity(name));

    public static Activity? Publish(string? parent, string eventType)
    {
        var span = Source.StartActivity("rabbitmq.publish", ActivityKind.Producer, ParseParent(parent));
        span?.SetTag("messaging.system", "rabbitmq");
        span?.SetTag("messaging.operation.type", "send");
        span?.SetTag("messaging.destination.name", RabbitMqTopology.EventsExchange);
        span?.SetTag("retailflow.event.type", OperationalLogging.EventType(eventType));
        return Safe(span);
    }

    public static string? ReadHeader(IDictionary<string, object?>? headers)
    {
        string? parent = null;
        if (headers?.TryGetValue("traceparent", out var value) == true)
        {
            parent = value switch
            {
                byte[] { Length: 55 } bytes => Encoding.ASCII.GetString(bytes),
                string { Length: 55 } text => text,
                _ => null
            };
        }
        return parent;
    }

    public static Activity? Consume(IDictionary<string, object?>? headers, string queue)
    {
        var span = Source.StartActivity("rabbitmq.process", ActivityKind.Consumer, ParseParent(ReadHeader(headers)));
        span?.SetTag("messaging.system", "rabbitmq");
        span?.SetTag("messaging.operation.type", "process");
        span?.SetTag("messaging.destination.name", queue is RabbitMqTopology.AuditQueue or RabbitMqTopology.OrderAnalyticsQueue
            ? queue : "unknown");
        return Safe(span);
    }

    // Propagate only a canonical W3C parent. Never forward tracestate, baggage or arbitrary headers.
    public static string? TraceParent(Activity? span)
    {
        if (span?.Source != Source || span.IdFormat != ActivityIdFormat.W3C)
        {
            return null;
        }
        var flags = span.Recorded ? "01" : "00";
        return $"00-{span.TraceId}-{span.SpanId}-{flags}";
    }

    public static IDictionary<string, object?>? Headers(Activity? span) =>
        TraceParent(span) is { } parent ? new Dictionary<string, object?> { ["traceparent"] = parent } : null;

    private static ActivityContext ParseParent(string? value) =>
        value is { Length: 55 } && value.StartsWith("00-", StringComparison.Ordinal) &&
        (value.EndsWith("-01", StringComparison.Ordinal) || value.EndsWith("-00", StringComparison.Ordinal)) &&
        ActivityContext.TryParse(value, null, isRemote: true, out var context) ? context : default;

    public void Dispose()
    {
        postgres.Dispose();
        provider.Dispose();
    }
}
