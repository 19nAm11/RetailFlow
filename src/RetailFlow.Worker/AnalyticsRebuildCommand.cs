using RetailFlow.Infrastructure.Observability;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RetailFlow.Infrastructure.Persistence;

namespace RetailFlow.Worker;

internal static class AnalyticsRebuildCommand
{
    public static async Task<int> RunAsync(IServiceProvider services, string[] args)
    {
        var apply = args is [_, "apply", _, _];
        if (!apply && args is not [_, "check"])
        {
            Console.Error.WriteLine("Usage: rebuild-analytics check | rebuild-analytics apply <database> <change-ticket>");
            return 2;
        }

        var runId = Guid.NewGuid();
        var request = apply ? new AnalyticsRebuildRequest(args[2], Environment.UserName, args[3]) : null;
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(AnalyticsRebuildCommand).FullName!);
        using var operationScope = logger.BeginScope(new LogCorrelation(runId, Operation: LogOperation.RebuildAnalytics));
        logger.LogInformation((int)LogCode.RebuildStarted, "Analytics rebuild started. Run {RunId}, apply {Apply}", runId, apply);
        await using var scope = services.CreateAsyncScope();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            var rebuild = scope.ServiceProvider.GetRequiredService<PostgresAnalyticsRebuild>();
            var report = await rebuild.RunAsync(runId, request, deadline.Token);
            Console.WriteLine(JsonSerializer.Serialize(report));
            if (!report.Consistent)
            {
                logger.LogError((int)LogCode.RebuildInconsistent, "Analytics rebuild failed consistency checks. Run {RunId}", runId);
                return 1;
            }

            logger.LogInformation((int)LogCode.RebuildCompleted, "Analytics rebuild completed. Run {RunId}, applied {Applied}, differences {Differences}",
                runId, report.Applied, report.ProjectionDifferences);
            return 0;
        }
        catch (Exception error)
        {
            logger.LogError((int)LogCode.RebuildInterrupted, "Analytics rebuild interrupted. Run {RunId}, failure {FailureType}", runId,
                OperationalLogging.Classify(error));
            return 1;
        }
    }
}
