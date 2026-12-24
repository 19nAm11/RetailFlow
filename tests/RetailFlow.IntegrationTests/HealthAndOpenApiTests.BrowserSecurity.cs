using System.Net;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class HealthAndOpenApiTests
{
    private const string Frontend = "https://staff.example.test";

    [Theory]
    [InlineData("*")]
    [InlineData("null")]
    [InlineData("https://*.example.test")]
    [InlineData("https://staff.example.test/")]
    [InlineData("https://staff.example.test/app")]
    [InlineData("https://staff.example.test?query")]
    [InlineData("https://staff.example.test#fragment")]
    [InlineData("https://user@staff.example.test")]
    [InlineData("http://staff.example.test")]
    [InlineData("https://staff.example.test,https://other.example.test")]
    public void InvalidCorsOriginFailsStartup(string origin)
    {
        using var factory = new ProbeFactory(Environments.Production, "192.0.2.10", frontendOrigin: origin);
        var error = Assert.Throws<OptionsValidationException>(() => factory.CreateClient());
        Assert.Contains("Cors:AllowedOrigins", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Production", "127.0.0.1", "/api/v1/orders")]
    [InlineData("Staging", "192.0.2.10", "/health/live")]
    [InlineData("Development", "192.0.2.10", "/api/v1/orders")]
    public async Task HttpCannotReachApiOrTrustForwardedScheme(string environment, string peer, string path)
    {
        using var factory = new ProbeFactory(environment, peer, frontendOrigin: Frontend);
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://api.example.test" + path);
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add("Origin", Frontend);
        using var response = await client.SendAsync(request);
        await AssertProblemAsync(response, HttpStatusCode.BadRequest, "https-required");
        Assert.Null(response.Headers.Location);
        Assert.False(response.Headers.Contains("Strict-Transport-Security"));
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        AssertSecurityHeaders(response);
    }

    [Fact]
    public async Task DevelopmentLoopbackAllowsHttpWithoutHsts()
    {
        using var factory = new ProbeFactory(Environments.Development, "::1");
        using var client = factory.CreateClient();
        foreach (var scheme in new[] { "http", "https" })
        {
            using var response = await client.GetAsync($"{scheme}://localhost/health/live");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.False(response.Headers.Contains("Strict-Transport-Security"));
            AssertSecurityHeaders(response);
        }
    }

    [Theory]
    [InlineData("/health/live", HttpStatusCode.OK)]
    [InlineData("/api/v1/health/ready", HttpStatusCode.Forbidden)]
    [InlineData("/openapi/v1.json", HttpStatusCode.NotFound)]
    [InlineData("/api/v1/stores", HttpStatusCode.Unauthorized)]
    public async Task SecurityHeadersApplyToSuccessChallengesAndErrors(string path, HttpStatusCode status)
    {
        using var factory = new ProbeFactory(Environments.Production, "192.0.2.10", frontendOrigin: Frontend);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("Origin", Frontend);
        using var response = await client.GetAsync(path);
        Assert.Equal(status, response.StatusCode);
        AssertSecurityHeaders(response);
        Assert.Equal("max-age=2592000", Assert.Single(response.Headers.GetValues("Strict-Transport-Security")));
        Assert.False(response.Headers.Contains("Access-Control-Allow-Credentials"));
        if (status == HttpStatusCode.Unauthorized)
        {
            Assert.Equal(Frontend, Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
            Assert.Contains("X-Correlation-ID", Assert.Single(response.Headers.GetValues("Access-Control-Expose-Headers")), StringComparison.Ordinal);
            Assert.Equal("Bearer", Assert.Single(response.Headers.WwwAuthenticate).Scheme);
        }
        else
        {
            Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        }
    }

    [Theory]
    [InlineData(Frontend, true)]
    [InlineData("https://staff.example.test:444", false)]
    [InlineData("https://staff.example.test.other.test", false)]
    [InlineData("http://staff.example.test", false)]
    [InlineData("null", false)]
    public async Task CorsPreflightOnlyGrantsExactOriginsAndApiHeaders(string origin, bool allowed)
    {
        using var factory = new ProbeFactory(Environments.Production, "192.0.2.10", frontendOrigin: Frontend);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Options, "/api/v1/orders");
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Access-Control-Request-Method", "POST");
        request.Headers.Add("Access-Control-Request-Headers", "authorization,content-type,idempotency-key");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Credentials"));
        Assert.Equal(allowed, response.Headers.Contains("Access-Control-Allow-Origin"));
        if (allowed)
        {
            Assert.Equal(Frontend, Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
            Assert.Equal(new[] { "GET", "POST", "PUT", "PATCH", "DELETE" }, Tokens("Access-Control-Allow-Methods"));
            Assert.Equal(new[] { "Authorization", "Content-Type", "Idempotency-Key" }, Tokens("Access-Control-Allow-Headers"));
        }

        string[] Tokens(string header) => Assert.Single(response.Headers.GetValues(header)).Split(',', StringSplitOptions.TrimEntries);
    }

    [Fact]
    public async Task CorsDoesNotReflectArbitraryRequestedMethodsOrHeaders()
    {
        using var factory = new ProbeFactory(Environments.Production, "192.0.2.10", frontendOrigin: Frontend);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Options, "/api/v1/orders");
        request.Headers.Add("Origin", Frontend);
        request.Headers.Add("Access-Control-Request-Method", "TRACE");
        request.Headers.Add("Access-Control-Request-Headers", "x-extra");
        using var response = await client.SendAsync(request);
        Assert.DoesNotContain("TRACE", Assert.Single(response.Headers.GetValues("Access-Control-Allow-Methods")), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("x-extra", Assert.Single(response.Headers.GetValues("Access-Control-Allow-Headers")), StringComparison.OrdinalIgnoreCase);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Credentials"));
    }

    private static void AssertSecurityHeaders(HttpResponseMessage response)
    {
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("DENY", Assert.Single(response.Headers.GetValues("X-Frame-Options")));
        Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
        Assert.Contains("frame-ancestors 'none'", Assert.Single(response.Headers.GetValues("Content-Security-Policy")), StringComparison.Ordinal);
        Assert.Contains("camera=()", Assert.Single(response.Headers.GetValues("Permissions-Policy")), StringComparison.Ordinal);
    }
}
