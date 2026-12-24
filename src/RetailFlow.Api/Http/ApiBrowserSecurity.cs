using Microsoft.Extensions.Options;
using RetailFlow.Api.Health;

namespace RetailFlow.Api.Http;

internal sealed class FrontendCorsOptions
{
    public string[] AllowedOrigins { get; set; } = [];

    public static bool IsOrigin(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.Port > 0 &&
        uri.HostNameType is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6 &&
        !value.Contains('*') && value == uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
}

internal static class ApiBrowserSecurity
{
    public static void AddBrowserSecurity(this WebApplicationBuilder builder)
    {
        builder.Services.AddCors();
        builder.Services.AddOptions<FrontendCorsOptions>().BindConfiguration("Cors")
            .Validate(options => options.AllowedOrigins is not null && options.AllowedOrigins.All(FrontendCorsOptions.IsOrigin),
                "Cors:AllowedOrigins must contain exact HTTPS origins without credentials, wildcards, paths or trailing slashes.")
            .ValidateOnStart();
        builder.Services.AddHsts(options => options.MaxAge = TimeSpan.FromDays(30));
    }

    public static void UseApiTransport(this WebApplication app)
    {
        var development = app.Environment.IsDevelopment();
        if (!development)
        {
            app.UseHsts();
        }

        app.Use(async (context, next) =>
        {
            if (context.Request.IsHttps || (development && HealthProbeAccess.IsLocal(context.Connection.RemoteIpAddress)))
            {
                await next(context);
                return;
            }

            // Never redirect a bearer request or replay a mutation over a different connection.
            await Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "HTTPS required",
                detail: "Send API requests over HTTPS.", extensions: new Dictionary<string, object?> { ["code"] = "https-required" })
                .ExecuteAsync(context);
        });
    }

    public static void UseFrontendCors(this WebApplication app)
    {
        var origins = app.Services.GetRequiredService<IOptions<FrontendCorsOptions>>().Value.AllowedOrigins;
        if (origins.Length == 0)
        {
            return;
        }

        app.UseWhen(context => context.Request.Path.StartsWithSegments("/api/v1") &&
            !context.Request.Path.StartsWithSegments("/api/v1/health"), branch =>
                branch.UseCors(policy => policy.WithOrigins(origins)
                    .WithMethods("GET", "POST", "PUT", "PATCH", "DELETE")
                    .WithHeaders("Authorization", "Content-Type", "Idempotency-Key")
                    .WithExposedHeaders("X-Correlation-ID", "Location", "Idempotency-Replayed", "Retry-After")));
    }
}
