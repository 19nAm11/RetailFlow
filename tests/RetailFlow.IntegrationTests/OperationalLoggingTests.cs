using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using RetailFlow.Infrastructure.Observability;
using Xunit;

namespace RetailFlow.IntegrationTests;

// Capture the actual formatter without redirecting process-wide stdout in parallel tests.
internal sealed class OperationalCapture : ILoggerProvider, ISupportExternalScope
{
    private IExternalScopeProvider? scopes;
    private readonly OperationalJsonFormatter formatter = new();
    private readonly ConcurrentQueue<string> lines = new();
    public IEnumerable<JsonElement> Records => lines.Select(line => JsonSerializer.Deserialize<JsonElement>(line));
    public void SetScopeProvider(IExternalScopeProvider provider) => scopes = provider;
    public void Dispose() { }
    public ILogger CreateLogger(string categoryName) => new CaptureLogger(this, categoryName);

    public void AssertAbsent(params string[] markers)
    {
        Assert.NotEmpty(lines);
        foreach (var marker in markers)
        {
            Assert.False(lines.Any(line => line.Contains(marker, StringComparison.Ordinal)), "A private marker reached structured logs.");
        }
    }

    private sealed class CaptureLogger(OperationalCapture capture, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> render)
        {
            var entry = new LogEntry<TState>(level, category, id, state, exception, render);
            using var writer = new StringWriter();
            capture.formatter.Write(entry, capture.scopes, writer);
            if (writer.GetStringBuilder().Length != 0)
            {
                capture.lines.Enqueue(writer.ToString());
            }
        }
    }
}

public sealed partial class ApiErrorTests
{
    [Fact]
    public async Task OperationalLogsKeepOnlyServerCorrelationAndRouteTemplate()
    {
        var capture = new OperationalCapture();
        await using var app = await StartTestApiAsync(capture);
        Assert.Equal(OperationalJsonFormatter.FormatterName,
            app.Services.GetRequiredService<IOptions<ConsoleLoggerOptions>>().Value.FormatterName);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("Authorization", "Bearer synthetic-bearer-marker");
        client.DefaultRequestHeaders.Add("Cookie", "sid=synthetic-cookie-marker");
        client.DefaultRequestHeaders.Add("X-Correlation-ID", "synthetic-correlation-marker");
        client.DefaultRequestHeaders.Add("Idempotency-Key", "synthetic-key-marker");
        using var data = new StringContent("""{"name":"body-marker@example.test","quantity":0,"kind":"standard"}""",
            Encoding.UTF8, "application/json");
        using var bad = await client.PostAsync(BodyRoute + "?q=synthetic-query-marker", data);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        using var missing = await client.GetAsync("/api/v1/path-marker");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var failed = await client.GetAsync("/api/v1/test-throw");
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        var id = Assert.Single(failed.Headers.GetValues("X-Correlation-ID"));
        capture.AssertAbsent("synthetic-bearer-marker", "synthetic-cookie-marker", "synthetic-correlation-marker",
            "synthetic-key-marker", "synthetic-query-marker", "path-marker", "body-marker", InternalDetail);
        var request = Assert.Single(capture.Records, row => row.GetProperty("Event").GetString() == "RequestCompleted" &&
            row.GetProperty("CorrelationId").GetString() == id);
        Assert.Equal("/api/v1/test-throw", request.GetProperty("Route").GetString());
        Assert.Equal(500, request.GetProperty("StatusCode").GetInt32());
        Assert.Contains(capture.Records, row => row.GetProperty("Event").GetString() == "RequestFailed" &&
            row.GetProperty("CorrelationId").GetString() == id);
    }

    [Fact]
    public void OperationalLogsDiscardAmbientScopesUnknownFieldsAndNestedExceptions()
    {
        const string marker = "synthetic-private-marker";
        var capture = new OperationalCapture();
        using var factory = LoggerFactory.Create(builder => builder.AddProvider(capture));
        var logger = factory.CreateLogger("RetailFlow.Worker.OutboxWorker");
        var eventId = Guid.NewGuid();
        var correlation = Guid.NewGuid();
        using var trusted = logger.BeginScope(new LogCorrelation(correlation));
        using var ambient = logger.BeginScope(new Dictionary<string, object> { ["Authorization"] = marker, ["CorrelationId"] = marker });
        var error = new IOException(marker, new Exception("inner-" + marker));
        logger.LogWarning((int)LogCode.DeliveryFailed, error,
            "Delivery {EventId} of type {EventType} on {Queue} failed with {ErrorCode}, private {Body} {Route}",
            eventId, marker, marker, "broker_unavailable", marker, marker);
        factory.CreateLogger("Microsoft.EntityFrameworkCore.Database.Command").LogError(error,
            "SQL {Sql} {ConnectionString}", marker, marker);
        factory.CreateLogger(marker).LogError(new EventId(1, marker), "Credential {Credential}", marker);

        capture.AssertAbsent(marker);
        var delivery = Assert.Single(capture.Records, row => row.GetProperty("Event").GetString() == "DeliveryFailed");
        Assert.Equal(eventId, delivery.GetProperty("EventId").GetGuid());
        Assert.Equal(correlation, delivery.GetProperty("CorrelationId").GetGuid());
        Assert.Equal("broker_unavailable", delivery.GetProperty("ErrorCode").GetString());
        Assert.Equal("unknown", delivery.GetProperty("EventType").GetString());
        Assert.Equal("Transport", delivery.GetProperty("FailureType").GetString());
        Assert.Contains(capture.Records, row => row.GetProperty("Event").GetString() == "DatabaseDiagnostic");
    }
}
