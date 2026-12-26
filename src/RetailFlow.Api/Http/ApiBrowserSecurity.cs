using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using IPNetwork = System.Net.IPNetwork;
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
    private static readonly IPNetwork[] PrivatePeers = [
        IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("172.16.0.0/12"), IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("127.0.0.1/32"), IPNetwork.Parse("fc00::/7"), IPNetwork.Parse("::1/128")];

    public static void AddBrowserSecurity(this WebApplicationBuilder builder, bool hosted)
    {
        builder.Services.AddCors();
        builder.Services.AddOptions<FrontendCorsOptions>().BindConfiguration("Cors")
            .Validate(options => string.IsNullOrEmpty(builder.Configuration["Cors:AllowedOrigins"]) &&
                    options.AllowedOrigins is not null && options.AllowedOrigins.All(FrontendCorsOptions.IsOrigin),
                "Cors:AllowedOrigins must contain exact HTTPS origins without credentials, wildcards, paths or trailing slashes.")
            .Validate(options => !hosted || options.AllowedOrigins is { Length: 0 },
                "Cors:AllowedOrigins must be empty for same-origin Azure deployments.")
            .ValidateOnStart();
        builder.Services.AddHsts(options => options.MaxAge = TimeSpan.FromDays(30));
    }

    public static void UseApiTransport(this WebApplication app, bool hosted)
    {
        var demo = hosted && app.Configuration["Deployment:Profile"] == "demo";
        if (hosted && app.Configuration.GetValue<bool>("ForwardedHeaders_Enabled"))
        {
            throw new InvalidOperationException("Hosted APIs require explicit proxy trust.");
        }
        if (demo)
        {
            UseDemoIngress(app);
        }
        var development = app.Environment.IsDevelopment();
        if (!development)
        {
            app.UseHsts();
        }

        app.Use(async (context, next) =>
        {
            var probe = context.GetEndpoint()?.Metadata.GetMetadata<HealthProbeEndpoint>() is not null;
            if ((hosted && context.Connection.LocalPort == 8081 && !probe) ||
                (demo && context.Connection.LocalPort != 8081 && probe))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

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

    private static void UseDemoIngress(WebApplication app)
    {
        // During linking only the private HTTPS probes work. No implicit loopback trust.
        var peers = app.Configuration["Deployment:IngressProxyCidrs"];
        if (string.IsNullOrEmpty(peers))
        {
            return;
        }
        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedProto,
            ForwardLimit = 1
        };
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        foreach (var peer in peers.Split(','))
        {
            if (!IPNetwork.TryParse(peer, out var range) ||
                range.PrefixLength < (range.BaseAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 24 : 120) ||
                !PrivatePeers.Any(network => network.Contains(range.BaseAddress) && range.PrefixLength >= network.PrefixLength))
            {
                throw new InvalidOperationException("Deployment:IngressProxyCidrs must identify narrow private ingress networks.");
            }
            options.KnownIPNetworks.Add(range);
        }

        // ACA replaces X-Forwarded-Proto. Never trust forwarded client addresses, hosts or chains.
        app.UseWhen(context => context.Connection.LocalPort == 8080 && context.Connection.RemoteIpAddress is not null &&
            context.Request.Headers["X-Forwarded-Proto"].ToString() == "https",
            branch => branch.UseForwardedHeaders(options));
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
