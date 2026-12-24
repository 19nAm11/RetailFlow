using System.Net;
using System.Text.Json;
using Xunit;

namespace RetailFlow.IntegrationTests;

internal static class HttpContract
{
    private static string AssertResponse(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.True(response.StatusCode == status,
            $"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.AbsolutePath} expected {(int)status}, got {(int)response.StatusCode}.");
        Assert.True(response.Headers.CacheControl?.NoStore);
        var correlationId = Assert.Single(response.Headers.GetValues("X-Correlation-ID"));
        Assert.True(Guid.TryParseExact(correlationId, "D", out var id));
        Assert.NotEqual(Guid.Empty, id);
        return correlationId;
    }

    public static async Task<JsonElement> SuccessAsync(HttpResponseMessage response, HttpStatusCode status, CancellationToken ct)
    {
        AssertResponse(response, status);
        if (status == HttpStatusCode.NoContent)
        {
            Assert.Null(response.Content.Headers.ContentType);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync(ct));
            return default;
        }

        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsByteArrayAsync(ct));
    }

    public static async Task RateLimitedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await ProblemAsync(response, HttpStatusCode.TooManyRequests, ct, "rate-limit-exceeded");
        Assert.InRange(response.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 1, 60);
    }

    public static async Task ProblemAsync(HttpResponseMessage response, HttpStatusCode status, CancellationToken ct, string? code = null)
    {
        var correlationId = AssertResponse(response, status);
        if (status == HttpStatusCode.Unauthorized)
        {
            Assert.Equal("Bearer", Assert.Single(response.Headers.WwwAuthenticate).Scheme);
        }
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        Assert.Equal((int)status, body.RootElement.GetProperty("status").GetInt32());
        var expectedCode = code ?? status switch
        {
            HttpStatusCode.Unauthorized => "authentication-required",
            HttpStatusCode.Forbidden => "forbidden",
            HttpStatusCode.NotFound => "not-found",
            _ => "validation-failed"
        };
        Assert.Equal(expectedCode, body.RootElement.GetProperty("code").GetString());
        Assert.Equal($"/api/v1/problems/{expectedCode}", body.RootElement.GetProperty("type").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.RootElement.GetProperty("title").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(body.RootElement.GetProperty("detail").GetString()));
        Assert.Equal(correlationId, body.RootElement.GetProperty("correlationId").GetString());
        Assert.Equal($"urn:uuid:{correlationId}", body.RootElement.GetProperty("instance").GetString());
        var hasErrors = body.RootElement.TryGetProperty("errors", out var errors);
        if (status == HttpStatusCode.BadRequest)
        {
            Assert.True(hasErrors, $"Missing validation errors on {response.RequestMessage?.RequestUri?.AbsolutePath}.");
        }
        if (hasErrors)
        {
            Assert.NotEmpty(errors.EnumerateObject());
            foreach (var field in errors.EnumerateObject())
            {
                Assert.NotEmpty(field.Value.EnumerateArray());
                Assert.All(field.Value.EnumerateArray(), error => Assert.False(string.IsNullOrWhiteSpace(error.GetString())));
            }
        }
    }
}
