using System.Text.Json;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;

namespace RetailFlow.Api.Http;

internal sealed class ApiProblemDetailsWriter : IProblemDetailsWriter
{
    public bool CanWrite(ProblemDetailsContext context) => true;

    public ValueTask WriteAsync(ProblemDetailsContext context)
    {
        var httpContext = context.HttpContext;
        var status = context.ProblemDetails.Status ?? httpContext.Response.StatusCode;
        var (defaultCode, title, detail) = DescribeStatus(status);
        var problem = status >= 500 || context.Exception is not null ? new ProblemDetails() : context.ProblemDetails;
        problem.Extensions.TryGetValue("code", out var explicitCode);
        var customCode = explicitCode as string;
        var code = customCode ?? defaultCode;

        problem.Status = status;
        problem.Title = customCode is null ? title : problem.Title ?? title;
        problem.Detail = customCode is null ? detail : problem.Detail ?? detail;
        problem.Type = $"/api/v1/problems/{code}";
        problem.Instance = $"urn:uuid:{httpContext.TraceIdentifier}";
        problem.Extensions["code"] = code;
        problem.Extensions["correlationId"] = httpContext.TraceIdentifier;

        if (problem is HttpValidationProblemDetails validation)
        {
            validation.Errors = validation.Errors
                .GroupBy(error => string.Join('.', error.Key.Split('.').Select(JsonNamingPolicy.CamelCase.ConvertName)))
                .ToDictionary(field => field.Key, field => field.SelectMany(error => error.Value).ToArray());
        }
        else if (status == StatusCodes.Status400BadRequest)
        {
            // Never forward parser exceptions, raw values or untrusted JSON property names.
            var field = code == "invalid-cursor" ? "cursor" :
                httpContext.GetEndpoint()?.Metadata.GetMetadata<IAcceptsMetadata>() is not null
                    ? "body" : "request";
            problem.Extensions["errors"] = new Dictionary<string, string[]> { [field] = [problem.Detail] };
        }

        httpContext.Response.StatusCode = status;
        httpContext.Response.Headers.CacheControl = "no-store";
        return new ValueTask(httpContext.Response.WriteAsJsonAsync(problem, problem.GetType(), options: null,
            contentType: "application/problem+json", cancellationToken: httpContext.RequestAborted));
    }

    private static (string Code, string Title, string Detail) DescribeStatus(int status) => status switch
    {
        400 => ("validation-failed", "Request validation failed", "Check the request body, route parameters, and query values."),
        401 => ("authentication-required", "Authentication required", "Supply valid credentials for this request."),
        403 => ("forbidden", "Forbidden", "You do not have permission to perform this request."),
        404 => ("not-found", "Not found", "The requested resource could not be found."),
        405 => ("method-not-allowed", "Method not allowed", "The HTTP method is not supported for this resource."),
        413 => ("request-too-large", "Request too large", "The request body exceeds the 64 KiB limit."),
        415 => ("unsupported-media-type", "Unsupported media type", "Send the request body as application/json."),
        429 => ("rate-limit-exceeded", "Rate limit exceeded", "Retry the request after the indicated delay."),
        500 => ("internal-error", "Internal server error", "An unexpected error occurred while processing the request."),
        503 => ("service-unavailable", "Service unavailable", "The service is temporarily unavailable."),
        _ => ($"http-{status}", ReasonPhrases.GetReasonPhrase(status), "The request could not be completed.")
    };
}
