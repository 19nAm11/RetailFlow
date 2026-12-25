using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using RetailFlow.Infrastructure.Messaging;
using RetailFlow.Infrastructure.Observability;
using Xunit;

namespace RetailFlow.IntegrationTests;

internal sealed class TraceCapture : BaseExporter<Activity>
{
    public ConcurrentQueue<Activity> Spans { get; } = new();

    public OperationalTracing Listen() => new(new LogIdentity(LogService.Worker, "Testing"),
        builder => builder.AddProcessor(new SimpleActivityExportProcessor(this)));

    public override ExportResult Export(in Batch<Activity> batch)
    {
        foreach (var span in batch)
        {
            Spans.Enqueue(span);
        }
        return ExportResult.Success;
    }
}

public sealed partial class ApiErrorTests
{
    [Fact]
    public async Task OperationalLogsExportOnlyApprovedConsoleFieldsWithoutAmbientState()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var receiver = builder.Build();
        var received = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.MapPost("/v1/logs", async (HttpContext context) =>
        {
            using var buffer = new MemoryStream();
            await context.Request.Body.CopyToAsync(buffer, context.RequestAborted);
            received.TrySetResult(buffer.ToArray());
            context.Response.ContentType = "application/x-protobuf";
        });
        await receiver.StartAsync();
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["OTEL_EXPORTER_OTLP_LOGS_ENDPOINT"] = receiver.Urls.Single() + "/v1/logs";
        var order = Guid.NewGuid();
        var correlation = Guid.NewGuid();
        using var factory = LoggerFactory.Create(logging => logging.AddOperationalLogs(LogService.Api, "Testing", config));
        var logger = factory.CreateLogger("RetailFlow.Api.Orders");
        using var activity = new Activity("private-marker").SetIdFormat(ActivityIdFormat.W3C).Start();
        activity.AddBaggage("identity", "private-marker");
        using var untrusted = logger.BeginScope(new Dictionary<string, object> { ["password"] = "private-marker" });
        using var scope = logger.BeginScope(new LogCorrelation(correlation, Operation: LogOperation.HttpRequest));
        logger.LogWarning((int)LogCode.OrderCreated, new Exception("private-marker"),
            "Do not forward private-marker {OrderId} {Body}", order, "private-marker");
        var payload = Encoding.UTF8.GetString(await received.Task.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Contains("RetailFlow.Api", payload);
        Assert.Contains("OrderCreated", payload);
        Assert.Contains("HttpRequest", payload);
        Assert.Contains(order.ToString("D"), payload);
        Assert.Contains(correlation.ToString("D"), payload);
        Assert.Contains(activity.TraceId.ToHexString(), payload);
        Assert.DoesNotContain("private-marker", payload);
    }

    [Fact]
    public async Task OperationalMetricsExportUsesOnlyTheSelectedMeterAndSafeDimensions()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var receiver = builder.Build();
        var received = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.MapPost("/v1/metrics", async (HttpContext http) =>
        {
            using var buffer = new MemoryStream();
            await http.Request.Body.CopyToAsync(buffer, http.RequestAborted);
            received.TrySetResult(buffer.ToArray());
            http.Response.ContentType = "application/x-protobuf";
        });
        await receiver.StartAsync();
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        Assert.Null(TelemetryExport.StartMetrics(config, LogService.Api, "Testing", "RetailFlow.Api"));
        config["OTEL_EXPORTER_OTLP_METRICS_ENDPOINT"] = receiver.Urls.Single() + "/v1/metrics";
        await using var app = await StartTestApiAsync();
        using var client = app.GetTestClient();
        using var provider = TelemetryExport.StartMetrics(config, LogService.Api, "Testing", "RetailFlow.Api");
        Assert.NotNull(provider);
        using var other = new System.Diagnostics.Metrics.Meter("private-marker");
        other.CreateCounter<long>("private-marker").Add(1);
        using var response = await client.GetAsync("/api/v1/private-marker?token=private-marker");
        Assert.True(provider.ForceFlush(10000));
        var bytes = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var payload = Encoding.UTF8.GetString(bytes);
        Assert.Contains("retailflow.http.requests", payload);
        Assert.Contains("retailflow.http.request.duration", payload);
        Assert.DoesNotContain("private-marker", payload);
    }

    [Fact]
    public async Task OperationalTracingExportsSanitizedOtlpToALoopbackReceiver()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var collector = builder.Build();
        var received = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        collector.MapPost("/v1/traces", async (HttpContext context) =>
        {
            using var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body, context.RequestAborted);
            received.TrySetResult(body.ToArray());
            context.Response.ContentType = "application/x-protobuf";
        });
        await collector.StartAsync();
        var settings = new ConfigurationBuilder().AddInMemoryCollection().Build();
        settings["OTEL_EXPORTER_OTLP_TRACES_ENDPOINT"] = collector.Urls.Single() + "/v1/traces";
        using (OperationalTracing.Start(settings, LogService.Api, "Development"))
        {
            using var root = new Activity("private-marker").SetIdFormat(ActivityIdFormat.W3C).Start();
            root.ActivityTraceFlags = ActivityTraceFlags.None;
            root.TraceStateString = "vendor=private-marker";
            root.AddBaggage("cookie", "private-marker");
            // A framework activity may exist even without an incoming parent or a framework exporter.
            await using var api = await StartTestApiAsync();
            using var client = api.GetTestClient();
            client.DefaultRequestHeaders.Add("Cookie", "sid=private-marker");
            using var response = await client.GetAsync("/api/v1/private-marker?token=private-marker");
            Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
        }

        var payload = Encoding.UTF8.GetString(await received.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("RetailFlow.Api", payload);
        Assert.Contains("http.request.method", payload);
        Assert.DoesNotContain("private-marker", payload);
    }

    [Fact]
    public async Task OperationalTracingRetainsIncomingParentAndOmitsPrivateHttpData()
    {
        var capture = new TraceCapture();
        using var tracing = capture.Listen();
        await using var app = await StartTestApiAsync();
        using var client = app.GetTestClient();
        const string trace = "123456789012345678901234567890ab";
        const string parent = "1234567890123456";
        const string marker = "private-marker";
        client.DefaultRequestHeaders.Add("traceparent", $"00-{trace}-{parent}-01");
        client.DefaultRequestHeaders.Add("tracestate", "vendor=" + marker);
        client.DefaultRequestHeaders.Add("baggage", "identity=" + marker);
        client.DefaultRequestHeaders.Add("Cookie", "session=" + marker);
        using var failed = await client.GetAsync("/api/v1/test-throw?access_token=" + marker);
        using var missing = await client.GetAsync("/api/v1/" + marker);
        var requests = capture.Spans.Where(span => span.TraceId.ToString() == trace && span.Kind == ActivityKind.Server).ToArray();
        Assert.Equal(2, requests.Length);
        Assert.All(requests, span =>
        {
            Assert.Equal(parent, span.ParentSpanId.ToString());
            Assert.True(string.IsNullOrEmpty(span.TraceStateString));
            Assert.Empty(span.Events);
            Assert.DoesNotContain(marker, span.DisplayName + string.Join(",", span.TagObjects));
        });
        Assert.Contains(requests, span => span.Status == ActivityStatusCode.Error &&
            span.GetTagItem("http.route") as string == "/api/v1/test-throw");
        Assert.Contains(requests, span => span.GetTagItem("http.route") is null &&
            span.GetTagItem("http.response.status_code") is 404);
    }

    [Fact]
    public void OperationalTracingUsesOnlyCanonicalParentsAndBoundedDestinations()
    {
        var capture = new TraceCapture();
        using var tracing = capture.Listen();
        using var request = OperationalTracing.Request()!;
        request.TraceStateString = "vendor=private-marker";
        request.AddBaggage("bearer", "private-marker");
        using var publish = OperationalTracing.Publish(OperationalTracing.TraceParent(request), "private-marker")!;
        var headers = OperationalTracing.Headers(publish)!;
        var header = Assert.IsType<string>(Assert.Single(headers).Value);
        Assert.Equal("00-" + request.TraceId + "-" + publish.SpanId + "-01", header);
        headers["traceparent"] = Encoding.ASCII.GetBytes(header);
        headers["baggage"] = "private=private-marker";
        headers["tracestate"] = "vendor=private-marker";
        using var process = OperationalTracing.Consume(headers, "private-marker")!;
        Assert.Equal(publish.SpanId, process.ParentSpanId);
        Assert.Equal(request.TraceId, process.TraceId);
        Assert.Null(process.TraceStateString);
        Assert.DoesNotContain(process.Baggage, pair => pair.Key == "private");
        Assert.Equal("unknown", process.GetTagItem("messaging.destination.name"));
        Assert.Equal("unknown", publish.GetTagItem("retailflow.event.type"));
        Assert.Null(OperationalTracing.ReadHeader(new Dictionary<string, object?> { ["traceparent"] = new byte[4096] }));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("private-marker")]
    [InlineData("00-00000000000000000000000000000000-1234567890123456-01")]
    [InlineData("00-12345678901234567890123456789012-0000000000000000-01")]
    public void OperationalTracingAcceptsLegacyOrMalformedDeliveries(string? value)
    {
        var capture = new TraceCapture();
        using var tracing = capture.Listen();
        using var span = OperationalTracing.Consume(new Dictionary<string, object?> { ["traceparent"] = value },
            RabbitMqTopology.AuditQueue);
        Assert.NotNull(span);
        Assert.False(span.HasRemoteParent);
        Assert.Equal(ActivityKind.Consumer, span.Kind);
    }

    [Fact]
    public void OperationalTracingRequiresAnExplicitCollectorWithoutEmbeddedCredentials()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        Assert.Null(OperationalTracing.Start(config, LogService.Api, "Testing"));
        config["OTEL_EXPORTER_OTLP_TRACES_ENDPOINT"] = "https://private-marker@collector.invalid/v1/traces";
        var error = Assert.Throws<InvalidOperationException>(() => OperationalTracing.Start(config, LogService.Worker, "Testing"));
        Assert.DoesNotContain("private-marker", error.Message);
    }
}
