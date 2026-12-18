using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;

namespace RetailFlow.Api.Http;

public static class ApiHttpDefaults
{
    private const int MaxRequestBodyBytes = 64 * 1024;

    public static void AddRetailFlowHttp(this WebApplicationBuilder builder)
    {
        builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = MaxRequestBodyBytes);
        builder.Logging.AddJsonConsole(options => options.IncludeScopes = true);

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

    public static void UseRetailFlowHttp(this WebApplication app)
    {
        app.UseMiddleware<ApiRequestContextMiddleware>();
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        app.UseRouting();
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

        if (context.GetEndpoint() is RouteEndpoint endpoint &&
            (context.Request.Query.Any(parameter => parameter.Value.Count > 1) ||
                (context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true &&
                    endpoint.Metadata.GetMetadata<IAcceptsMetadata>() is null)))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        await next(context);
    }
}
