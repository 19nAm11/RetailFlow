using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RetailFlow.Api.Http;
using RetailFlow.Api.Orders;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class ApiErrorTests
{
    private const string BodyRoute = "/api/v1/test-body";
    private const string ValidJson = """{"name":"sample","quantity":1,"kind":"standard"}""";
    private const string InternalDetail = "synthetic-internal-detail";

    [Fact]
    public async Task HttpMetricsCountEachRequestOnceAndUseOnlyBoundedRouteLabels()
    {
        using var metrics = new MessagingMetricProbe();
        await using var app = await StartTestApiAsync();
        using var client = app.GetTestClient();
        using var missing = await client.GetAsync("/api/v1/customer-private-value?q=secret-marker");
        using var failed = await client.GetAsync("/api/v1/test-throw");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal(2, metrics.TotalSamples("retailflow.http.requests"));
        Assert.Equal(2, metrics.TotalSamples("retailflow.http.request.duration"));
        foreach (var (route, status) in new[] { ("unmatched", "404"), ("/api/v1/test-throw", "500") })
        {
            Assert.Equal(1d, metrics.Sum("retailflow.http.requests", ("method", "GET"), ("route", route), ("status", status)));
            Assert.True(metrics.Last("retailflow.http.request.duration", ("method", "GET"), ("route", route), ("status", status)) >= 0);
        }
    }

    [Fact]
    public async Task UnknownEndpointReturnsNotFoundWithServerCorrelationId()
    {
        using var factory = new WebApplicationFactory<Program>();
        using var productionFactory = factory.WithWebHostBuilder(builder => builder
            .UseEnvironment(Environments.Production)
            .ConfigureAppConfiguration((_, configuration) =>
            {
                configuration.Sources.Clear();
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Database:ConnectionString"] = "Host=database.invalid;Database=retailflow_test",
                    ["Authentication:Authority"] = "https://identity.invalid",
                    ["Authentication:Audience"] = "retailflow-test"
                });
            }));
        using var client = productionFactory.CreateClient(new() { BaseAddress = HttpsApiFactory.Address });
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/missing?value=synthetic-query");
        var clientId = Guid.NewGuid().ToString("D");
        request.Headers.Add("X-Correlation-ID", clientId);
        request.Headers.Accept.ParseAdd("text/html");

        using var response = await client.SendAsync(request);
        using var problem = await AssertProblemAsync(response, HttpStatusCode.NotFound, "not-found");

        Assert.NotEqual(clientId, problem.RootElement.GetProperty("correlationId").GetString());
        Assert.DoesNotContain("synthetic-query", problem.RootElement.GetRawText());
    }

    [Theory]
    [InlineData("""{"name":"synthetic-invalid","quantity":}""")]
    [InlineData("""{"name":"sample","quantity":"1","kind":"standard"}""")]
    [InlineData("""{"name":"sample","quantity":1,"kind":1}""")]
    [InlineData("""{"name":"sample","quantity":1,"kind":"synthetic-invalid"}""")]
    [InlineData("""{"name":"sample","quantity":1,"kind":"standard","synthetic-invalid":true}""")]
    [InlineData("""{"name":"sample","quantity":1,"kind":"standard","quantity":2}""")]
    [InlineData("""{"name":"sample","kind":"standard"}""")]
    [InlineData("""{"name":null,"quantity":1,"kind":"standard"}""")]
    public async Task InvalidJsonReturnsValidationProblem(string json)
    {
        await using var app = await StartTestApiAsync();
        using var client = app.GetTestClient();
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(BodyRoute, content);
        using var problem = await AssertProblemAsync(response, HttpStatusCode.BadRequest, "validation-failed");

        Assert.DoesNotContain("synthetic-invalid", problem.RootElement.GetRawText());
    }

    [Fact]
    public async Task UnsupportedContentTypeReturnsProblem()
    {
        await using var app = await StartTestApiAsync();
        using var client = app.GetTestClient();
        using var content = new StringContent(ValidJson, Encoding.UTF8, "text/plain");
        using var response = await client.PostAsync(BodyRoute, content);
        using var problem = await AssertProblemAsync(response, HttpStatusCode.UnsupportedMediaType, "unsupported-media-type");
    }

    [Fact]
    public async Task FieldValidationPreservesErrorsUnderCamelCasePaths()
    {
        await using var app = await StartTestApiAsync();
        using var client = app.GetTestClient();
        using var content = new StringContent("""{"name":"sample","quantity":0,"kind":"standard"}""", Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(BodyRoute, content);
        using var problem = await AssertProblemAsync(response, HttpStatusCode.BadRequest, "validation-failed");

        Assert.Equal("Quantity must be positive.", problem.RootElement.GetProperty("errors").GetProperty("quantity")[0].GetString());
    }

    [Theory]
    [InlineData("/api/v1/test-no-body")]
    [InlineData("/api/v1/test-body?limit=1&limit=2")]
    public async Task UnexpectedBodyOrDuplicateQueryReturnsValidationProblem(string path)
    {
        await using var app = await StartTestApiAsync();
        using var client = app.GetTestClient();
        using var content = new StringContent(ValidJson, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(path, content);
        using var problem = await AssertProblemAsync(response, HttpStatusCode.BadRequest, "validation-failed");
    }

    [Theory]
    [InlineData(65536, HttpStatusCode.NoContent)]
    [InlineData(65537, HttpStatusCode.RequestEntityTooLarge)]
    public async Task BodySizeLimitRejectsOnlyRequestsAbove64KiB(int size, HttpStatusCode expectedStatus)
    {
        const string prefix = "{\"name\":\"";
        const string suffix = "\",\"quantity\":1,\"kind\":\"standard\"}";
        var json = prefix + new string('a', size - prefix.Length - suffix.Length) + suffix;
        await using var app = await StartTestApiAsync();
        using var client = app.GetTestClient();
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(BodyRoute, content);

        Assert.Equal(expectedStatus, response.StatusCode);
        if (expectedStatus == HttpStatusCode.RequestEntityTooLarge)
        {
            using var problem = await AssertProblemAsync(response, expectedStatus, "request-too-large");
        }
        else
        {
            AssertCorrelationId(response);
            Assert.Empty(await response.Content.ReadAsStringAsync());
        }
    }

    [Theory]
    [InlineData("/api/v1/test-throw")]
    [InlineData("/api/v1/test-work-cancellation")]
    [InlineData("/api/v1/test-explicit-error")]
    public async Task ServerErrorsReturnSafeProblemDetailsInProduction(string path)
    {
        await using var app = await StartTestApiAsync();
        using var client = app.GetTestClient();
        using var response = await client.GetAsync(path);
        using var problem = await AssertProblemAsync(response, HttpStatusCode.InternalServerError, "internal-error");

        Assert.Equal("DENY", Assert.Single(response.Headers.GetValues("X-Frame-Options")));
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("An unexpected error occurred while processing the request.", problem.RootElement.GetProperty("detail").GetString());
        Assert.DoesNotContain(InternalDetail, problem.RootElement.GetRawText());
        Assert.DoesNotContain(nameof(InvalidOperationException), problem.RootElement.GetRawText());
    }

    [Fact]
    public async Task ClientCancellationDoesNotWriteServerErrorBody()
    {
        await using var app = await StartTestApiAsync();
        using var client = app.GetTestClient();
        using var response = await client.GetAsync("/api/v1/test-client-cancellation");

        Assert.Equal(499, (int)response.StatusCode);
        AssertCorrelationId(response);
        Assert.Empty(await response.Content.ReadAsStringAsync());
    }

    private static async Task<WebApplication> StartTestApiAsync(OperationalCapture? capture = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer();
        builder.AddRetailFlowHttp();
        if (capture is not null)
        {
            builder.Logging.AddProvider(capture);
        }

        var app = builder.Build();
        app.UseRetailFlowHttp();
        app.MapPost(BodyRoute, (TestRequest body) => body.Quantity < 1
            ? Results.ValidationProblem(new Dictionary<string, string[]> { ["Quantity"] = ["Quantity must be positive."] })
            : Results.NoContent());
        app.MapPost(OrderContractTestRoute, (CreateOrderRequest body, HttpRequest request) =>
            body.Validate(request.Headers, out _) ?? TypedResults.NoContent());
        app.MapPost("/api/v1/test-no-body", () => Results.NoContent());
        app.MapGet("/api/v1/test-throw", IResult () => throw new InvalidOperationException(InternalDetail));
        app.MapGet("/api/v1/test-work-cancellation", IResult () => throw new OperationCanceledException(InternalDetail));
        app.MapGet("/api/v1/test-explicit-error", () => Results.Problem(detail: InternalDetail));
        app.MapGet("/api/v1/test-client-cancellation", (HttpContext context, CancellationToken cancellationToken) =>
        {
            Assert.Equal(context.RequestAborted, cancellationToken);
            context.RequestAborted = new CancellationToken(canceled: true);
            context.RequestAborted.ThrowIfCancellationRequested();
            return Results.NoContent();
        });
        await app.StartAsync();
        app.GetTestServer().BaseAddress = HttpsApiFactory.Address;
        return app;
    }

    private static async Task<JsonDocument> AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var correlationId = AssertCorrelationId(response);

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal((int)status, body.RootElement.GetProperty("status").GetInt32());
        Assert.Equal(code, body.RootElement.GetProperty("code").GetString());
        Assert.Equal($"/api/v1/problems/{code}", body.RootElement.GetProperty("type").GetString());
        Assert.Equal($"urn:uuid:{correlationId}", body.RootElement.GetProperty("instance").GetString());
        Assert.Equal(correlationId, body.RootElement.GetProperty("correlationId").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.RootElement.GetProperty("title").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(body.RootElement.GetProperty("detail").GetString()));
        return body;
    }

    private static string AssertCorrelationId(HttpResponseMessage response)
    {
        var correlationId = Assert.Single(response.Headers.GetValues("X-Correlation-ID"));
        Assert.True(Guid.TryParseExact(correlationId, "D", out _));
        return correlationId;
    }

    private sealed record TestRequest(string Name, int Quantity, TestKind Kind);

    private enum TestKind { Standard }
}
