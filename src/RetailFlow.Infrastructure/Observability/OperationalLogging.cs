using Microsoft.Extensions.Configuration;
using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using RabbitMQ.Client.Exceptions;
using RetailFlow.Application.Inventory;
using RetailFlow.Application.Orders;
using RetailFlow.Infrastructure.Messaging;
using RetailFlow.Infrastructure.Persistence;

namespace RetailFlow.Infrastructure.Observability;

public enum LogService { Api, Worker }

public enum LogOperation
{
    HttpRequest, ExpireOrders, DispatchOutbox, ConsumeEvent, ConsumerSession, VerifyTopology,
    SampleMessaging, RecoverEvent, RebuildAnalytics
}

public sealed record LogCorrelation(Guid CorrelationId, Guid? EventId = null, string? RecoveryTarget = null,
    LogOperation? Operation = null)
{
    internal ActivityTraceId TraceId { get; } = OperationalLogging.CurrentTraceId();
}

public sealed class LogIdentity(LogService service, string? environment)
{
    public string ServiceName { get; } = service switch
    {
        LogService.Api => "RetailFlow.Api",
        LogService.Worker => "RetailFlow.Worker",
        _ => throw new ArgumentOutOfRangeException(nameof(service))
    };

    // Host settings can contain private text. Only known deployment labels may leave the process.
    public string EnvironmentName { get; } = environment?.ToUpperInvariant() switch
    {
        "DEVELOPMENT" => "Development",
        "STAGING" => "Staging",
        "PRODUCTION" or null => "Production",
        "TESTING" => "Testing",
        _ => "Other"
    };
}

public enum FailureKind { Database, Broker, Timeout, Cancelled, Transport, Configuration, Unexpected }

public static class OperationalLogging
{
    // Exceptions escaping Main are normally printed with all inner messages, even before DI exists.
    public static int HostFailed(Exception error, LogService service, string? environment)
    {
        var fields = CreateRecord(new LogIdentity(service, environment), LogLevel.Critical, nameof(LogCode.HostFailed),
            (int)LogCode.HostFailed, "HostStartup");
        fields["FailureType"] = Classify(error).ToString();
        WriteRecord(fields, Console.Error);
        return 1;
    }

    internal static ActivityTraceId CurrentTraceId() =>
        Activity.Current is { TraceId: var id } && id != default ? id : ActivityTraceId.CreateRandom();

    internal static Dictionary<string, object?> CreateRecord(LogIdentity host, LogLevel level, string eventName, int code,
        string operation) => new()
        {
            ["Timestamp"] = DateTimeOffset.UtcNow,
            ["LogLevel"] = level.ToString(),
            ["ServiceName"] = host.ServiceName,
            ["Environment"] = host.EnvironmentName,
            ["Operation"] = operation,
            ["Event"] = eventName,
            ["Code"] = code
        };

    internal static void WriteRecord(Dictionary<string, object?> fields, TextWriter writer)
    {
        // Startup and unscoped framework diagnostics may have no request or message context.
        if (!fields.ContainsKey("TraceId"))
        {
            fields["TraceId"] = CurrentTraceId().ToHexString();
        }
        if (!fields.ContainsKey("CorrelationId"))
        {
            fields["CorrelationId"] = Guid.NewGuid();
        }
        writer.WriteLine(JsonSerializer.Serialize(fields));
    }

    public static void AddOperationalLogs(this ILoggingBuilder logging, LogService service, string environment, IConfiguration configuration)
    {
        // No parallel Debug, EventSource or default console sink with unfiltered state.
        logging.ClearProviders();
        logging.Services.AddSingleton(new LogIdentity(service, environment));
        if (TelemetryExport.Endpoint(configuration, "OTEL_EXPORTER_OTLP_LOGS_ENDPOINT") is { } endpoint)
        {
            logging.Services.AddSingleton(services => new OperationalLogExport(services.GetRequiredService<LogIdentity>(), endpoint));
        }
        logging.Services.Configure<LoggerFactoryOptions>(options => options.ActivityTrackingOptions = ActivityTrackingOptions.None);
        logging.AddConsole().AddConsoleFormatter<OperationalJsonFormatter, ConsoleFormatterOptions>();
        logging.Services.PostConfigure<ConsoleLoggerOptions>(options => options.FormatterName = OperationalJsonFormatter.FormatterName);
    }

    public static FailureKind Classify(Exception error) => error switch
    {
        DbException or DbUpdateException or RetryLimitExceededException or OrderTransactionBusyException => FailureKind.Database,
        RabbitMQClientException => FailureKind.Broker,
        TimeoutException => FailureKind.Timeout,
        OperationCanceledException => FailureKind.Cancelled,
        IOException or System.Net.Sockets.SocketException or System.Security.Authentication.AuthenticationException => FailureKind.Transport,
        OptionsValidationException => FailureKind.Configuration,
        _ => FailureKind.Unexpected
    };

    public static string EventType(string type) => type is InventoryAdjusted.EventType or OrderReserved.EventType
        or OrderConfirmed.EventType or OrderCancelled.EventType or OrderExpired.EventType ? type : "unknown";

    public static string? OutboxError(string? code) => code is null or "invalid_envelope" or "unroutable" or
        "broker_nack" or "broker_unavailable" or "publish_timeout" or "publish_unconfirmed" or "retry_budget_exhausted"
        ? code : "unknown";
}

// Never call the message formatter or serialize Exception, untyped scopes, arbitrary objects or category names.
public sealed class OperationalJsonFormatter(LogIdentity host, OperationalLogExport? export = null) : ConsoleFormatter(FormatterName)
{
    public const string FormatterName = "retailflow";

    public override void Write<TState>(in LogEntry<TState> entry, IExternalScopeProvider? scopes, TextWriter writer)
    {
        var code = entry.Category.StartsWith("RetailFlow.", StringComparison.Ordinal)
            ? Enum.GetName((LogCode)entry.EventId.Id) : null;
        if (code is null && entry.LogLevel < LogLevel.Warning && entry.Category != "Microsoft.Hosting.Lifetime")
        {
            return;
        }

        var eventName = code ?? Source(entry.Category);
        var fields = OperationalLogging.CreateRecord(host, entry.LogLevel, eventName, entry.EventId.Id, eventName);
        if (entry.Exception is not null)
        {
            fields["FailureType"] = OperationalLogging.Classify(entry.Exception).ToString();
        }

        if (code is not null && entry.State is IEnumerable<KeyValuePair<string, object?>> state)
        {
            foreach (var (key, value) in state)
            {
                AddField(fields, key, value);
            }
        }

        scopes?.ForEachScope(static (scope, output) =>
        {
            if (scope is LogCorrelation correlation)
            {
                output["TraceId"] = correlation.TraceId.ToHexString();
                AddField(output, "CorrelationId", correlation.CorrelationId);
                if (correlation.Operation is { } operation && Enum.GetName(operation) is { } name)
                {
                    output["Operation"] = name;
                }
                AddField(output, "EventId", correlation.EventId);
                AddField(output, "RecoveryTarget", correlation.RecoveryTarget);
            }
        }, fields);
        OperationalLogging.WriteRecord(fields, writer);
        export?.Emit(entry.LogLevel, entry.EventId.Id, eventName, fields);
    }

    private static string Source(string category) => category switch
    {
        "Microsoft.Hosting.Lifetime" => "HostLifetime",
        _ when category.StartsWith("Microsoft.EntityFrameworkCore.", StringComparison.Ordinal) ||
            category.StartsWith("Npgsql.", StringComparison.Ordinal) => "DatabaseDiagnostic",
        _ => "HostDiagnostic"
    };

    private static void AddField(Dictionary<string, object?> fields, string key, object? value)
    {
        object? approved = (key, value) switch
        {
            ("CorrelationId" or "EventId" or "RunId" or "OrderId" or "StoreId" or "ProductId" or "MovementId",
                Guid id) when id != Guid.Empty => id,
            ("Route", RoutePattern route) => route.RawText,
            ("Route", null) => "(unmatched)",
            ("Method", "GET" or "POST" or "PATCH" or "PUT" or "DELETE" or "HEAD" or "OPTIONS" or "OTHER") => value,
            ("StatusCode" or "AttemptCount" or "ReplyCode" or "Prefetch" or "Seconds" or "RetryDelaySeconds"
                or "ElapsedMilliseconds" or "Differences" or "UnpublishedCount" or "QuarantinedCount"
                or "OldestUnpublishedSeconds" or "OldestPendingSeconds" or "DeadLetterReadyCount",
                int or long or ushort or uint) => value,
            ("Seconds" or "RetryDelaySeconds" or "ElapsedMilliseconds" or "OldestUnpublishedSeconds"
                or "OldestPendingSeconds", double number) when double.IsFinite(number) => number,
            ("RequestAborted" or "IsActive" or "Apply" or "Applied" or "Settled" or "Quarantined" or "Retryable"
                or "Redelivered" or "BacklogActive", bool flag) => flag,
            ("FailureType", FailureKind failure) => failure.ToString(),
            ("Outcome", OrderClosureOutcome outcome) => outcome.ToString(),
            ("EventType", string type) => OperationalLogging.EventType(type),
            ("RecoveryTarget", "Audit" or "Analytics" or "Outbox") => value,
            ("CacheOperation", "read" or "fill" or "invalidate") => value,
            ("Source", "postgres" or "rabbitmq") => value,
            ("Exchange", RabbitMqTopology.EventsExchange) => value,
            ("Queue", RabbitMqTopology.AuditQueue or RabbitMqTopology.OrderAnalyticsQueue or
                RabbitMqTopology.AuditDeadLetterQueue or RabbitMqTopology.OrderAnalyticsDeadLetterQueue) => value,
            ("ErrorCode", string code) => OperationalLogging.OutboxError(code),
            ("Reason", "transient" or "retry_budget_unavailable" or "permanent_failure" or
                "settlement_failure" or "session_disconnected") => value,
            _ => null
        };
        if (approved is not null)
        {
            fields[key] = approved;
        }
    }
}
