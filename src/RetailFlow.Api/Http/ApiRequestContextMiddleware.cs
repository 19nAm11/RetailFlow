using RetailFlow.Infrastructure.Observability;
using System.Diagnostics;
using Microsoft.AspNetCore.Diagnostics;

namespace RetailFlow.Api.Http;

internal sealed class ApiRequestContextMiddleware(RequestDelegate next, ApiMetrics metrics, ILogger<ApiRequestContextMiddleware> logger)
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

        // ASP.NET can create a local, unsampled hosting activity even for a new browser request.
        // Only a valid incoming W3C parent should decide sampling for our exported server span.
        var hosting = Activity.Current;
        try
        {
            if (OperationalTracing.Enabled)
            {
                Activity.Current = null;
            }
            await ProcessRequestAsync(context, requestId);
        }
        finally
        {
            Activity.Current = hosting;
        }
    }

    private async Task ProcessRequestAsync(HttpContext context, Guid requestId)
    {
        var parents = context.Request.Headers["traceparent"];
        using var span = OperationalTracing.Request(parents.Count == 1 ? parents[0] : null);
        using var scope = logger.BeginScope(new LogCorrelation(requestId, Operation: LogOperation.HttpRequest));
        var started = Stopwatch.GetTimestamp();
        var unhandled = false;
        try
        {
            await next(context);
        }
        catch
        {
            unhandled = true;
            span?.SetStatus(ActivityStatusCode.Error);
            throw;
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
            var status = unhandled && !context.Response.HasStarted ? 500 : context.Response.StatusCode;
            metrics.Request(method, route?.RawText, status, context.RequestAborted.IsCancellationRequested, started);
            span?.SetTag("http.request.method", method);
            span?.SetTag("http.response.status_code", context.Response.StatusCode);
            if (route?.RawText is { } template)
            {
                span?.SetTag("http.route", template);
                if (span is not null)
                {
                    span.DisplayName = $"{method} {template}";
                }
            }
            if (context.Response.StatusCode >= 500)
            {
                span?.SetStatus(ActivityStatusCode.Error);
            }
            logger.LogInformation((int)LogCode.RequestCompleted, "HTTP {Method} {Route} completed with {StatusCode} in {ElapsedMilliseconds} ms. Aborted {RequestAborted}",
                method, route, context.Response.StatusCode,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds, context.RequestAborted.IsCancellationRequested);
        }
    }
}
