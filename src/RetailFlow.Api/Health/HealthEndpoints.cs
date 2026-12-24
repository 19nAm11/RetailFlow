using System.Net;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using RetailFlow.Api.Http;
using RetailFlow.Infrastructure.Health;

namespace RetailFlow.Api.Health;

internal static class HealthEndpoints
{
    private const string ReadinessTag = "ready";

    public static void AddRetailFlowHealth(this IServiceCollection services)
    {
        services.AddOptions<ReadinessOptions>()
            .BindConfiguration("Readiness")
            .Validate(options => options.AllowedNetworks is not null && options.AllowedNetworks.All(network =>
                    IPNetwork.TryParse(network, out var range) && range.PrefixLength > 0),
                "Readiness:AllowedNetworks must contain valid IPv4 or IPv6 CIDRs with a nonzero prefix length.")
            .ValidateOnStart();
        services.AddSingleton<HealthProbeAccess>();
        services.AddHealthChecks().AddCheck<PostgresHealthCheck>("postgresql", tags: [ReadinessTag],
            timeout: TimeSpan.FromSeconds(3));
    }

    public static void MapRetailFlowHealth(this WebApplication app)
    {
        MapProbes(app.MapGroup("/health").WithTags("Health"));
        MapProbes(app.MapGroup("/api/v1/health").WithTags("Health"));
    }

    private static void MapProbes(RouteGroupBuilder group)
    {
        group.WithMetadata(RequestBudget.Probes);
        group.MapGet("/live", CheckLiveness).WithSummary("Check that the API process is responsive");
        group.MapGet("/ready", CheckReadinessAsync)
            .WithSummary("Check PostgreSQL readiness from the operations network")
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }

    private static Ok<HealthResponse> CheckLiveness(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        return TypedResults.Ok(new HealthResponse("ok"));
    }

    private static async Task<Results<Ok<HealthResponse>, StatusCodeHttpResult>> CheckReadinessAsync(
        HttpContext context, HealthProbeAccess access, HealthCheckService checks, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!access.CanCheckReadiness(context.Connection.RemoteIpAddress))
        {
            return TypedResults.StatusCode(StatusCodes.Status403Forbidden);
        }

        var report = await checks.CheckHealthAsync(check => check.Tags.Contains(ReadinessTag), cancellationToken);
        return report.Status == HealthStatus.Healthy
            ? TypedResults.Ok(new HealthResponse("ok"))
            : TypedResults.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    private sealed record HealthResponse(string Status);
}
