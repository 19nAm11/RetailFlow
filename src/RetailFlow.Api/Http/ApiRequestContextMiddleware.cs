using RetailFlow.Infrastructure.Observability;
using System.Diagnostics;
using Microsoft.AspNetCore.Diagnostics;

namespace RetailFlow.Api.Http;

internal sealed class ApiRequestContextMiddleware(RequestDelegate next, ILogger<ApiRequestContextMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var requestId = Guid.NewGuid();
        var correlationId = requestId.ToString("D");
        context.TraceIdentifier = correlationId;
        context.Response.OnStarting(() =>
        {
            var headers = context.Response.Headers;
            headers["X-Correlation-ID"] = correlationId;
            headers.CacheControl = "no-store";
            headers.XContentTypeOptions = "nosniff";
            headers.XFrameOptions = "DENY";
            headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            headers["Referrer-Policy"] = "no-referrer";
            headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
            return Task.CompletedTask;
        });

        using var scope = logger.BeginScope(new LogCorrelation(requestId));
        var started = Stopwatch.GetTimestamp();
        try
        {
            await next(context);
        }
        finally
        {
            var endpoint = context.GetEndpoint() ?? context.Features.Get<IExceptionHandlerFeature>()?.Endpoint;
            var route = (endpoint as RouteEndpoint)?.RoutePattern;
            var method = context.Request.Method switch
            {
                "GET" or "HEAD" or "POST" or "PUT" or "PATCH" or "DELETE" or "OPTIONS" => context.Request.Method,
                _ => "OTHER"
            };
            logger.LogInformation((int)LogCode.RequestCompleted, "HTTP {Method} {Route} completed with {StatusCode} in {ElapsedMilliseconds} ms. Aborted {RequestAborted}",
                method, route, context.Response.StatusCode,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds, context.RequestAborted.IsCancellationRequested);
        }
    }
}
