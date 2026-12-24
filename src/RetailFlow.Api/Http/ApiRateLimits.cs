using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;

namespace RetailFlow.Api.Http;

public sealed class ApiRateLimits
{
    public int Peer { get; set; } = 1200;
    public int Probes { get; set; } = 120;
    public int Anonymous { get; set; } = 120;
    public int Reads { get; set; } = 600;
    public int Writes { get; set; } = 120;
    public int OrderCreation { get; set; } = 60;
    public int Profile { get; set; } = 60;
    public int Onboarding { get; set; } = 20;

    internal bool IsValid() =>
        new[] { Peer, Probes, Anonymous, Reads, Writes, OrderCreation, Profile, Onboarding }
            .All(value => value is >= 1 and <= 1000000);
}

// Endpoint metadata keeps aliases, case differences and trailing slashes in the same bucket.
internal sealed class RequestBudget(Func<ApiRateLimits, int> permits)
{
    internal static readonly RequestBudget Probes = new(limits => limits.Probes);
    internal static readonly RequestBudget OrderCreation = new(limits => limits.OrderCreation);
    internal static readonly RequestBudget Profile = new(limits => limits.Profile);
    internal static readonly RequestBudget Onboarding = new(limits => limits.Onboarding);

    private static readonly RequestBudget Peer = new(limits => limits.Peer);
    private static readonly RequestBudget Anonymous = new(limits => limits.Anonymous);
    private static readonly RequestBudget Reads = new(limits => limits.Reads);
    private static readonly RequestBudget Writes = new(limits => limits.Writes);

    private RateLimitPartition<(RequestBudget, string)> Partition(ApiRateLimits limits, string key) =>
        RateLimitPartition.GetFixedWindowLimiter((this, key), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = permits(limits),
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        });

    private static string PeerKey(HttpContext http) =>
        http.Connection.RemoteIpAddress?.MapToIPv6().ToString() ?? "unknown";

    internal static PartitionedRateLimiter<HttpContext> BeforeAuthentication(ApiRateLimits limits) =>
        PartitionedRateLimiter.Create<HttpContext, (RequestBudget, string)>(http =>
        {
            var budget = http.GetEndpoint()?.Metadata.GetMetadata<RequestBudget>() == Probes ? Probes : Peer;
            return budget.Partition(limits, PeerKey(http));
        });

    internal static PartitionedRateLimiter<HttpContext> AfterAuthentication(ApiRateLimits limits) =>
        PartitionedRateLimiter.Create<HttpContext, (RequestBudget, string)>(http =>
        {
            var budget = http.GetEndpoint()?.Metadata.GetMetadata<RequestBudget>();
            if (budget == Probes)
            {
                return RateLimitPartition.GetNoLimiter((Probes, string.Empty));
            }

            // The API validates one configured issuer. Never partition by a raw token, body or request header.
            if (http.User.Identity?.IsAuthenticated != true || http.User.FindFirst("sub")?.Value is not { } subject)
            {
                return Anonymous.Partition(limits, PeerKey(http));
            }

            budget ??= HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method) ? Reads : Writes;
            return budget.Partition(limits, subject);
        });
}

internal static class ApiRateLimiting
{
    internal static async Task DescribeAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context,
        CancellationToken cancellationToken)
    {
        var schema = await context.GetOrCreateSchemaAsync(typeof(ProblemDetails), cancellationToken: cancellationToken);
        foreach (var path in document.Paths.Values)
        {
            if (path.Operations is null)
            {
                continue;
            }

            foreach (var operation in path.Operations.Values)
            {
                operation.Responses ??= new OpenApiResponses();
                operation.Responses["429"] = new OpenApiResponse
                {
                    Description = "Request budget exhausted. Wait before retrying. Preserve any idempotency key.",
                    Headers = new Dictionary<string, IOpenApiHeader>
                    {
                        ["Retry-After"] = new OpenApiHeader
                        {
                            Required = true,
                            Description = "Delay in seconds.",
                            Schema = new OpenApiSchema { Type = JsonSchemaType.Integer, Minimum = "1" }
                        }
                    },
                    Content = new Dictionary<string, OpenApiMediaType> { ["application/problem+json"] = new() { Schema = schema } }
                };
            }
        }
    }

    internal static void AddRequestLimits(this IServiceCollection services)
    {
        services.AddOptions<ApiRateLimits>().BindConfiguration("RateLimits", binder => binder.ErrorOnUnknownConfiguration = true)
            .Validate(limits => limits.IsValid(), "RateLimits values must be between 1 and 1000000 requests per minute.")
            .ValidateOnStart();
        services.AddSingleton(provider => RequestBudget.BeforeAuthentication(provider.GetRequiredService<IOptions<ApiRateLimits>>().Value));
        services.AddRateLimiter();
        services.AddOptions<RateLimiterOptions>().Configure<IOptions<ApiRateLimits>>((options, limits) =>
        {
            options.GlobalLimiter = RequestBudget.AfterAuthentication(limits.Value);
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = (context, _) =>
            {
                Reject(context.HttpContext, context.Lease);
                return ValueTask.CompletedTask;
            };
        });
    }

    internal static void UsePeerLimit(this WebApplication app)
    {
        // Reject bursts before token parsing or discovery. AttemptAcquire never queues a request.
        var limiter = app.Services.GetRequiredService<PartitionedRateLimiter<HttpContext>>();
        app.Use(async (http, next) =>
        {
            using var lease = limiter.AttemptAcquire(http);
            if (!lease.IsAcquired)
            {
                Reject(http, lease);
                return;
            }

            await next(http);
        });
    }

    private static void Reject(HttpContext http, RateLimitLease lease)
    {
        var seconds = lease.TryGetMetadata(MetadataName.RetryAfter, out var delay)
            ? Math.Max(1, (int)Math.Ceiling(delay.TotalSeconds)) : 60;
        http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        http.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        // The existing status code middleware writes the common, correlated ProblemDetails response.
    }
}
