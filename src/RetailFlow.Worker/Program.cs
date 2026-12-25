using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Messaging;
using RetailFlow.Infrastructure.Observability;
using RetailFlow.Infrastructure.Persistence;

namespace RetailFlow.Worker;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        HostApplicationBuilder? builder = null;
        try
        {
            if (args is ["declare-topology"])
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var connection = Environment.GetEnvironmentVariable("Messaging__ConnectionUri");
                if (!Uri.TryCreate(connection, UriKind.Absolute, out var uri) ||
                    uri.Scheme is not ("amqp" or "amqps") || string.IsNullOrEmpty(uri.Host))
                {
                    throw new InvalidOperationException("A topology operator connection is required.");
                }

                await RabbitMqTopology.DeclareAsync(connection!, deadline.Token);
                return 0;
            }

            var recoverEvent = args is ["recover-event", ..];
            var rebuildAnalytics = args is ["rebuild-analytics", ..];
            builder = Host.CreateApplicationBuilder(recoverEvent || rebuildAnalytics ? [] : args);
            return await RunAsync(builder, args, recoverEvent, rebuildAnalytics);
        }
        catch (Exception error)
        {
            return OperationalLogging.HostFailed(error, LogService.Worker,
                builder?.Environment.EnvironmentName ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT"));
        }
    }

    private static async Task<int> RunAsync(HostApplicationBuilder builder, string[] args, bool recoverEvent, bool rebuildAnalytics)
    {
        using var tracing = OperationalTracing.Start(builder.Configuration, LogService.Worker, builder.Environment.EnvironmentName);
        builder.Logging.AddOperationalLogs(LogService.Worker, builder.Environment.EnvironmentName, builder.Configuration);
        if (recoverEvent || rebuildAnalytics)
        {
            // Reserve stdout for the restricted maintenance report. Keep diagnostics on stderr.
            builder.Services.PostConfigure<ConsoleLoggerOptions>(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
        }
        if (rebuildAnalytics)
        {
            builder.Services.AddRetailFlowMaintenanceOptions(builder.Configuration);
        }
        else
        {
            builder.Services.AddRetailFlowWorkerOptions(builder.Configuration);
        }
        builder.Services.AddRetailFlowPersistence();
        if (recoverEvent)
        {
            builder.Services.AddScoped<EventRecovery>();
            using var maintenanceHost = builder.Build();
            return await EventRecoveryCommand.RunAsync(maintenanceHost.Services, args);
        }

        if (rebuildAnalytics)
        {
            builder.Services.AddScoped<PostgresAnalyticsRebuild>();
            using var maintenanceHost = builder.Build();
            return await AnalyticsRebuildCommand.RunAsync(maintenanceHost.Services, args);
        }

        using var metrics = TelemetryExport.StartMetrics(builder.Configuration, LogService.Worker, builder.Environment.EnvironmentName, MessagingMetrics.MeterName);
        MessagingMetrics.AddTo(builder.Services);
        builder.Services.AddHostedService<OrderExpiryWorker>();
        builder.Services.AddHostedService<RabbitMqTopologyStartup>();
        builder.Services.AddScoped<IOutboxPublisher, RabbitMqOutboxPublisher>();
        builder.Services.AddHostedService<OutboxWorker>();
        builder.Services.AddScoped<IAuditEventHandler, ProcessedAuditEventHandler>();
        builder.Services.AddHostedService<RabbitMqAuditConsumer>();
        builder.Services.AddScoped<OrderAnalyticsEventHandler>();
        builder.Services.AddHostedService<RabbitMqOrderAnalyticsConsumer>();
        builder.Services.AddHostedService<MessagingMonitor>();

        using var host = builder.Build();
        await host.RunAsync();
        return 0;
    }
}
