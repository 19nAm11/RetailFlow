using RetailFlow.Infrastructure.Observability;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace RetailFlow.Worker;

internal static class EventRecoveryCommand
{
    private static readonly JsonSerializerOptions PlanJson = new() { Converters = { new JsonStringEnumConverter<EventRecoveryTarget>() } };

    public static async Task<int> RunAsync(IServiceProvider services, string[] args)
    {
        var target = args.ElementAtOrDefault(2) switch
        {
            "outbox" => EventRecoveryTarget.Outbox,
            "audit" => EventRecoveryTarget.Audit,
            "analytics" => EventRecoveryTarget.Analytics,
            _ => (EventRecoveryTarget?)null
        };
        var apply = args is [_, "apply", _, _, _, _, _];
        if ((!apply && args is not [_, "inspect", _, _]) || target is null ||
            !Guid.TryParseExact(args[3], "D", out var eventId) || eventId == Guid.Empty)
        {
            Console.Error.WriteLine("Usage: recover-event inspect <outbox|audit|analytics> <event-id>");
            Console.Error.WriteLine("       recover-event apply <outbox|audit|analytics> <event-id> <fingerprint> <ticket> <approver>");
            return 2;
        }

        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(EventRecoveryCommand).FullName!);
        using var operationScope = logger.BeginScope(new LogCorrelation(Guid.NewGuid(), eventId, target.Value.ToString(), LogOperation.RecoverEvent));
        await using var scope = services.CreateAsyncScope();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var recovery = scope.ServiceProvider.GetRequiredService<EventRecovery>();
            if (apply)
            {
                await recovery.ApplyAsync(target.Value, eventId, new(args[4], args[5], Environment.UserName, args[6]), timeout.Token);
            }
            else
            {
                var plan = await recovery.InspectAsync(target.Value, eventId, timeout.Token);
                Console.WriteLine(JsonSerializer.Serialize(plan, PlanJson));
            }

            return 0;
        }
        catch (Exception error)
        {
            logger.LogError((int)LogCode.RecoveryCommandFailed, "Recovery command failed for {EventId} on {RecoveryTarget}. Failure {FailureType}",
                eventId, target.Value.ToString(), OperationalLogging.Classify(error));
            return 1;
        }
    }
}
