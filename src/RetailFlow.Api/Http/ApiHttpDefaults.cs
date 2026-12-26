using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using RetailFlow.Infrastructure.Observability;

namespace RetailFlow.Api.Http;

// A legacy query hint on detail and closure routes is never a source of authorization or filtering.
internal sealed class IgnoredStoreHint;

public static class ApiHttpDefaults
{
    private const int MaxRequestBodyBytes = 64 * 1024;

    public static void AddRetailFlowHttp(this WebApplicationBuilder builder, bool hosted = false)
    {
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = MaxRequestBodyBytes;
        });
        builder.AddBrowserSecurity(hosted);
        builder.Services.AddRequestLimits();
        builder.Services.AddMetrics();
        builder.Services.AddSingleton<ApiMetrics>();
        builder.Logging.AddOperationalLogs(LogService.Api, builder.Environment.EnvironmentName, builder.Configuration);

        builder.Services.AddSingleton<IProblemDetailsWriter, ApiProblemDetailsWriter>();
        builder.Services.AddProblemDetails();
        builder.Services.AddExceptionHandler<ApiExceptionHandler>();
        builder.Services.AddValidation();
        builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            var serializer = options.SerializerOptions;
            serializer.PropertyNameCaseInsensitive = false;
            serializer.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
            serializer.AllowDuplicateProperties = false;
            serializer.NumberHandling = JsonNumberHandling.Strict;
            serializer.RespectRequiredConstructorParameters = true;
            serializer.RespectNullableAnnotations = true;
            serializer.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
        });
    }

    public static void UseRetailFlowHttp(this WebApplication app, bool hosted = false)
    {
        app.UseMiddleware<ApiRequestContextMiddleware>();
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        app.UseRouting();
        app.UseApiTransport(hosted);
        app.UseFrontendCors();
        app.UsePeerLimit();
        app.Use(EnforceRequestConventionsAsync);
    }

    private static async Task EnforceRequestConventionsAsync(HttpContext context, RequestDelegate next)
    {
        if (context.Request.ContentLength > MaxRequestBodyBytes)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize &&
            (bodySize.MaxRequestBodySize is null || bodySize.MaxRequestBodySize > MaxRequestBodyBytes))
        {
            bodySize.MaxRequestBodySize = MaxRequestBodyBytes;
        }

        if (context.Request.Query.Any(parameter => parameter.Value.Count > 1))
        {
            await TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["query"] = ["Supply each query parameter only once."] })
                .ExecuteAsync(context);
            return;
        }

        if (context.GetEndpoint() is RouteEndpoint endpoint &&
            context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true &&
            endpoint.Metadata.GetMetadata<IAcceptsMetadata>() is null)
        {
            await TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["body"] = ["This operation accepts no body."] })
                .ExecuteAsync(context);
            return;
        }

        await next(context);
    }

    internal static async Task ValidateQueryAsync(HttpContext context, RequestDelegate next)
    {
        // Query DTOs enforce their own allowlists. Check other business routes after authorization.
        if (context.Request.Query.Count > 0 && context.GetEndpoint() is RouteEndpoint endpoint &&
            endpoint.Metadata.GetMetadata<IAuthorizeData>() is not null &&
            !endpoint.Metadata.GetOrderedMetadata<IParameterBindingMetadata>().Any(parameter =>
                parameter.ParameterInfo.IsDefined(typeof(FromQueryAttribute), inherit: false)))
        {
            var acceptsHint = endpoint.Metadata.GetMetadata<IgnoredStoreHint>() is not null;
            if (!acceptsHint || context.Request.Query.Count != 1 ||
                !QueryValues.TryReadId(context.Request.Query["storeId"], out _))
            {
                var message = acceptsHint ? "Omit the query or supply a single valid storeId." : "This operation accepts no query parameters.";
                await TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["query"] = [message] }).ExecuteAsync(context);
                return;
            }
        }

        await next(context);
    }
}
