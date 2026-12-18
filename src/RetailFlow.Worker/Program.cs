using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Messaging;
using RetailFlow.Infrastructure.Persistence;

namespace RetailFlow.Worker;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var recoverEvent = args is ["recover-event", ..];
        var rebuildAnalytics = args is ["rebuild-analytics", ..];
        var builder = Host.CreateApplicationBuilder(recoverEvent || rebuildAnalytics ? [] : args);
        builder.Logging.AddJsonConsole(options =>
        {
            options.IncludeScopes = true;
            options.UseUtcTimestamp = true;
            options.TimestampFormat = "O";
        });
        builder.Services.AddRetailFlowWorkerOptions(builder.Configuration);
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
