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
        logger.LogInformation("Analytics rebuild started. Run {RunId}, apply {Apply}, database {Database}, operator {OperatorName}, ticket {Ticket}",
            runId, apply, request?.ExpectedDatabase, Environment.UserName, request?.Ticket);
        await using var scope = services.CreateAsyncScope();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            var rebuild = scope.ServiceProvider.GetRequiredService<PostgresAnalyticsRebuild>();
            var report = await rebuild.RunAsync(runId, request, deadline.Token);
            Console.WriteLine(JsonSerializer.Serialize(report));
            if (!report.Consistent)
            {
                logger.LogError("Analytics rebuild failed consistency checks. Run {RunId}, database {Database}", runId, report.Database);
                return 1;
            }

            logger.LogInformation("Analytics rebuild completed. Run {RunId}, database {Database}, applied {Applied}, differences {Differences}",
                runId, report.Database, report.Applied, report.ProjectionDifferences);
            return 0;
        }
        catch (Exception error)
        {
            logger.LogError("Analytics rebuild interrupted. Run {RunId}, failure {Failure}", runId,
                error is Npgsql.PostgresException postgres ? postgres.SqlState : error.GetType().Name);
            return 1;
        }
    }
}
