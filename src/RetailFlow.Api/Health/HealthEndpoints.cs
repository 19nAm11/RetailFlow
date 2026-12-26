using System.Net;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using RetailFlow.Api.Http;
using RetailFlow.Infrastructure.Health;

namespace RetailFlow.Api.Health;

// Only the server-mapped probes opt out of bearer discovery. Readiness still checks the socket peer.
internal sealed class HealthProbeEndpoint : Microsoft.AspNetCore.Authorization.IAllowAnonymous;

internal static class HealthEndpoints
{
    private const string ReadinessTag = "ready";
    private const string PrimaryDatabase = "postgresql";
    private static readonly IPNetwork[] PrivateProbeRanges = [
        IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("172.16.0.0/12"), IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("127.0.0.0/8"), IPNetwork.Parse("fc00::/7"), IPNetwork.Parse("::1/128")];

    public static void AddRetailFlowHealth(this IServiceCollection services, IConfiguration configuration, bool hosted)
    {
        services.AddOptions<ReadinessOptions>()
            .BindConfiguration("Readiness")
            .Validate(options => string.IsNullOrEmpty(configuration["Readiness:AllowedNetworks"]) &&
                    options.AllowedNetworks is not null && options.AllowedNetworks.All(network =>
                        IPNetwork.TryParse(network, out var range) && range.PrefixLength > 0 &&
                        (!hosted || PrivateProbeRanges.Any(privateRange => range.PrefixLength >= privateRange.PrefixLength &&
                            privateRange.Contains(range.BaseAddress)))),
                "Readiness:AllowedNetworks must contain valid IPv4 or IPv6 CIDRs with a nonzero prefix length, confined to private or loopback ranges on Azure.")
            .Validate(options => !hosted || options.AllowedNetworks is { Length: > 0 },
                "Readiness:AllowedNetworks requires private probe peer CIDRs for Azure deployments.")
            .ValidateOnStart();
        services.AddSingleton<HealthProbeAccess>();
        services.AddHealthChecks().AddCheck<PostgresHealthCheck>(PrimaryDatabase, tags: [ReadinessTag],
            timeout: TimeSpan.FromSeconds(3));
    }

    public static void MapRetailFlowHealth(this WebApplication app)
    {
        MapProbes(app.MapGroup("/health").WithTags("Health"));
        MapProbes(app.MapGroup("/api/v1/health").WithTags("Health"));
    }

    private static void MapProbes(RouteGroupBuilder group)
    {
        group.WithMetadata(RequestBudget.Probes, new HealthProbeEndpoint());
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
        HttpContext context, HealthProbeAccess access, HealthCheckService checks,
        IHostApplicationLifetime lifetime, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!access.CanCheckReadiness(context.Connection.RemoteIpAddress))
        {
            return TypedResults.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!lifetime.ApplicationStarted.IsCancellationRequested || lifetime.ApplicationStopping.IsCancellationRequested)
        {
            return TypedResults.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        var report = await checks.CheckHealthAsync(check => check.Tags.Contains(ReadinessTag), cancellationToken);
        return !lifetime.ApplicationStopping.IsCancellationRequested && report.Entries.ContainsKey(PrimaryDatabase) &&
            report.Status == HealthStatus.Healthy
            ? TypedResults.Ok(new HealthResponse("ok"))
            : TypedResults.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    private sealed record HealthResponse(string Status);
}
