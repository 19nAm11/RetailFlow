using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed class HealthAndOpenApiTests
{
    [Fact]
    public async Task EveryBusinessEndpointRequiresAnApplicationPolicyAndChallengesAnonymousRequests()
    {
        using var factory = new ProbeFactory(Environments.Production, "192.0.2.10");
        using var client = factory.CreateClient();
        var endpoints = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText?.StartsWith("/api/v1/", StringComparison.Ordinal) == true)
            .Where(endpoint => endpoint.RoutePattern.RawText is not ("/api/v1/health/live" or "/api/v1/health/ready"))
            .ToArray();
        Assert.Contains(endpoints, endpoint => endpoint.RoutePattern.RawText == "/api/v1/orders");
        Assert.Contains(endpoints, endpoint => endpoint.RoutePattern.RawText == "/api/v1/inventory/adjustments");
        foreach (var endpoint in endpoints)
        {
            var path = endpoint.RoutePattern.RawText!;
            Assert.Null(endpoint.Metadata.GetMetadata<IAllowAnonymous>());
            var authorization = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>();
            var policy = Assert.Single(authorization).Policy;
            if (path == "/api/v1/users/onboarding")
            {
                Assert.Equal("ExternalIdentity", policy);
            }
            else
            {
                Assert.Contains(policy, new[] { "Authenticated", "AdminOnly", "StoreRead", "InventoryWrite", "InventoryAuditRead", "OrderWrite" });
            }
            foreach (var parameter in endpoint.RoutePattern.Parameters)
            {
                path = path.Replace($"{{{parameter.Name}:guid}}", Guid.NewGuid().ToString(), StringComparison.Ordinal);
            }
            foreach (var method in endpoint.Metadata.GetRequiredMetadata<IHttpMethodMetadata>().HttpMethods)
            {
                using var request = new HttpRequestMessage(new HttpMethod(method), path);
                request.Headers.Referrer = new Uri("https://example.invalid/demo");
                request.Headers.Add("Origin", "https://example.invalid");
                using var response = await client.SendAsync(request);
                Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
                Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{method} {path} returned {response.StatusCode}");
            }
        }
    }

    [Fact]
    public async Task CrossOriginPreflightDoesNotAuthorizeBrowserWrites()
    {
        using var factory = new ProbeFactory(Environments.Production, "192.0.2.10");
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Options, "/api/v1/orders");
        request.Headers.Add("Origin", "https://example.invalid");
        request.Headers.Add("Access-Control-Request-Method", "POST");
        request.Headers.Add("Access-Control-Request-Headers", "authorization,content-type");
        using var response = await client.SendAsync(request);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.False(response.Headers.Contains("Access-Control-Allow-Credentials"));
    }

    [Theory]
    [InlineData("/health/live")]
    [InlineData("/api/v1/health/live")]
    public async Task LivenessIsPublicAndSkipsDependencyChecks(string path)
    {
        var database = new ProbeCheck(HealthCheckResult.Unhealthy());
        using var factory = new ProbeFactory(Environments.Production, "192.0.2.10", database);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(path);

        await AssertHealthyAsync(response);
        Assert.Equal(0, database.Calls);
    }

    [Theory]
    [InlineData(nameof(Environments.Development), "::1", null, "/health/ready")]
    [InlineData(nameof(Environments.Production), "::ffff:10.42.0.12", "10.42.0.0/24", "/api/v1/health/ready")]
    public async Task ReadinessRunsOnlyRequiredChecksForAnAllowedPeer(
        string environment, string peer, string? allowedNetwork, string path)
    {
        var database = new ProbeCheck(HealthCheckResult.Healthy());
        using var factory = new ProbeFactory(environment, peer, database, allowedNetwork);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(path);

        await AssertHealthyAsync(response);
        Assert.Equal(1, database.Calls);
    }

    [Fact]
    public async Task UnavailablePostgresFailsReadinessWhileLivenessStaysHealthy()
    {
        using var factory = new ProbeFactory(Environments.Development, "127.0.0.1");
        using var client = factory.CreateClient();

        using var readiness = await client.GetAsync("/health/ready");
        await AssertProblemAsync(readiness, HttpStatusCode.ServiceUnavailable, "service-unavailable");
        var content = await readiness.Content.ReadAsStringAsync();
        Assert.DoesNotContain("synthetic-probe-credential", content);
        Assert.DoesNotContain("127.0.0.1", content);
        Assert.DoesNotContain("postgresql", content, StringComparison.OrdinalIgnoreCase);

        using var liveness = await client.GetAsync("/health/live");
        await AssertHealthyAsync(liveness);
    }

    [Theory]
    [InlineData(nameof(Environments.Production), "127.0.0.1", null)]
    [InlineData(nameof(Environments.Production), "192.0.2.10", "10.42.0.0/24")]
    [InlineData(nameof(Environments.Development), "192.0.2.10", "192.0.2.0/24")]
    public async Task ReadinessRejectsAnUntrustedPeerBeforeCheckingPostgres(
        string environment, string peer, string? allowedNetwork)
    {
        var database = new ProbeCheck(HealthCheckResult.Healthy());
        using var factory = new ProbeFactory(environment, peer, database, allowedNetwork);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health/ready");
        request.Headers.Add("X-Forwarded-For", "10.42.0.12");
        using var response = await client.SendAsync(request);

        await AssertProblemAsync(response, HttpStatusCode.Forbidden, "forbidden");
        Assert.Equal(0, database.Calls);
    }

    [Fact]
    public async Task LocalDevelopmentOpenApiDescribesTheHealthEndpoints()
    {
        using var factory = new ProbeFactory(Environments.Development, "127.0.0.1");
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/openapi/v1.json");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.StartsWith("3.", document.RootElement.GetProperty("openapi").GetString());
        var paths = document.RootElement.GetProperty("paths");
        Assert.True(paths.TryGetProperty("/health/live", out _));
        var readiness = paths.GetProperty("/api/v1/health/ready").GetProperty("get").GetProperty("responses");
        Assert.True(readiness.TryGetProperty("200", out _));
        Assert.True(readiness.TryGetProperty("403", out _));
        Assert.True(readiness.TryGetProperty("503", out _));
    }

    [Fact]
    public async Task LocalDevelopmentOpenApiDescribesProductCreationAndLocation()
    {
        using var factory = new ProbeFactory(Environments.Development, "127.0.0.1");
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/openapi/v1.json");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var paths = document.RootElement.GetProperty("paths");
        var products = paths.GetProperty("/api/v1/products");
        var list = products.GetProperty("get");
        Assert.Equal(new[] { "cursor", "isActive", "limit", "search", "sort" }, list.GetProperty("parameters").EnumerateArray()
            .Select(parameter => parameter.GetProperty("name").GetString()).Order(StringComparer.Ordinal));
        var create = products.GetProperty("post");
        Assert.Contains("MFA", create.GetProperty("description").GetString(), StringComparison.Ordinal);
        var schemas = document.RootElement.GetProperty("components").GetProperty("schemas");
        var request = create.GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("schema");
        var requestSchema = schemas.GetProperty(request.GetProperty("$ref").GetString()!.Split('/')[^1]);
        Assert.Equal(new[] { "name", "sku", "unitPrice" }, requestSchema.GetProperty("required").EnumerateArray()
            .Select(field => field.GetString()).Order(StringComparer.Ordinal));
        var responses = create.GetProperty("responses");
        foreach (var status in new[] { "201", "400", "401", "403", "409", "413", "415" })
        {
            Assert.True(responses.TryGetProperty(status, out _), $"The documented endpoint is missing HTTP {status}.");
        }

        var location = responses.GetProperty("201").GetProperty("headers").GetProperty("Location");
        Assert.True(location.GetProperty("required").GetBoolean());
        Assert.Equal("uri-reference", location.GetProperty("schema").GetProperty("format").GetString());

        var productDetail = paths.GetProperty("/api/v1/products/{productId}");
        var detail = productDetail.GetProperty("get");
        var detailResponses = detail.GetProperty("responses");
        foreach (var status in new[] { "200", "401", "403", "404" })
        {
            Assert.True(detailResponses.TryGetProperty(status, out _), $"Product detail is missing HTTP {status} in OpenAPI.");
        }

        Assert.Equal(ResponseSchemaReference(responses.GetProperty("201")), ResponseSchemaReference(detailResponses.GetProperty("200")));

        var patch = productDetail.GetProperty("patch").GetProperty("responses");
        Assert.True(patch.TryGetProperty("409", out _));
        Assert.Equal(ResponseSchemaReference(detailResponses.GetProperty("200")), ResponseSchemaReference(patch.GetProperty("200")));

        static string? ResponseSchemaReference(JsonElement response) => response.GetProperty("content").GetProperty("application/json")
            .GetProperty("schema").GetProperty("$ref").GetString();
    }

    [Fact]
    public async Task LocalDevelopmentOpenApiShowsTheOrderCreationContractAndExamples()
    {
        using var factory = new ProbeFactory(Environments.Development, "127.0.0.1");
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/openapi/v1.json");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var paths = document.RootElement.GetProperty("paths");
        var operation = paths.GetProperty("/api/v1/orders").GetProperty("post");
        Assert.Equal("Create an order", operation.GetProperty("summary").GetString());
        Assert.True(operation.GetProperty("security")[0].TryGetProperty("bearer", out _));
        var header = Assert.Single(operation.GetProperty("parameters").EnumerateArray());
        Assert.Equal("Idempotency-Key", header.GetProperty("name").GetString());
        Assert.True(header.GetProperty("required").GetBoolean());
        Assert.Equal(128, header.GetProperty("schema").GetProperty("maxLength").GetInt32());
        Assert.Equal("^[A-Za-z0-9._-]{1,128}$", header.GetProperty("schema").GetProperty("pattern").GetString());

        var body = operation.GetProperty("requestBody");
        Assert.True(body.GetProperty("required").GetBoolean());
        var request = JsonContentOf(body);
        var schema = request.GetProperty("schema");
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(new[] { "items", "storeId" }, FieldNames(schema));
        var items = schema.GetProperty("properties").GetProperty("items");
        Assert.Equal(1, items.GetProperty("minItems").GetInt32());
        Assert.Equal(50, items.GetProperty("maxItems").GetInt32());
        var line = items.GetProperty("items");
        Assert.False(line.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(new[] { "productId", "quantity" }, FieldNames(line));
        Assert.Equal(1, line.GetProperty("properties").GetProperty("quantity").GetProperty("minimum").GetInt32());
        var requestExample = request.GetProperty("example");
        Assert.Equal(2, requestExample.GetProperty("items").GetArrayLength());

        var responses = operation.GetProperty("responses");
        var created = responses.GetProperty("201");
        var replay = responses.GetProperty("200");
        var components = document.RootElement.GetProperty("components").GetProperty("schemas");
        var detail = paths.GetProperty("/api/v1/stores/{storeId}/orders/{orderId}").GetProperty("get")
            .GetProperty("responses").GetProperty("200");
        var detailSchema = ResolveSchema(JsonContentOf(detail).GetProperty("schema"), components);
        var expectedFields = new[] { "closedAt", "createdAt", "currency", "expiresAt", "id", "items", "status", "storeId", "totalAmount" };
        Assert.Equal(expectedFields, FieldNames(detailSchema));
        Assert.Equal(expectedFields, FieldNames(ResolveSchema(JsonContentOf(created).GetProperty("schema"), components)));
        Assert.Equal(expectedFields, FieldNames(ResolveSchema(JsonContentOf(replay).GetProperty("schema"), components)));
        var createdExample = JsonContentOf(created).GetProperty("example");
        var replayExample = JsonContentOf(replay).GetProperty("example");
        Assert.Equal("reserved", createdExample.GetProperty("status").GetString());
        Assert.Equal("confirmed", replayExample.GetProperty("status").GetString());
        Assert.Equal(requestExample.GetProperty("storeId").GetGuid(), createdExample.GetProperty("storeId").GetGuid());
        Assert.Equal(createdExample.GetProperty("id").GetGuid(), replayExample.GetProperty("id").GetGuid());
        Assert.Equal(16.50m, createdExample.GetProperty("totalAmount").GetDecimal());
        Assert.Equal(4.50m, createdExample.GetProperty("items")[0].GetProperty("unitPrice").GetDecimal());
        Assert.False(created.GetProperty("headers").GetProperty("Idempotency-Replayed").GetProperty("example").GetBoolean());
        Assert.True(replay.GetProperty("headers").GetProperty("Idempotency-Replayed").GetProperty("example").GetBoolean());
        Assert.Equal(created.GetProperty("headers").GetProperty("Location").GetProperty("example").GetString(),
            replay.GetProperty("headers").GetProperty("Location").GetProperty("example").GetString());
        foreach (var status in new[] { "400", "401", "403", "409", "413", "415" })
        {
            Assert.True(responses.GetProperty(status).GetProperty("content").TryGetProperty("application/problem+json", out _));
        }

        static JsonElement JsonContentOf(JsonElement element) => element.GetProperty("content").GetProperty("application/json");
        static JsonElement ResolveSchema(JsonElement schema, JsonElement components) => schema.TryGetProperty("$ref", out var reference)
            ? components.GetProperty(reference.GetString()!.Split('/')[^1])
            : schema;
        static IEnumerable<string> FieldNames(JsonElement schema) => schema.GetProperty("properties").EnumerateObject()
            .Select(property => property.Name).Order(StringComparer.Ordinal);
    }

    [Theory]
    [InlineData(nameof(Environments.Development), "192.0.2.10", HttpStatusCode.Forbidden, "forbidden")]
    [InlineData(nameof(Environments.Staging), "127.0.0.1", HttpStatusCode.NotFound, "not-found")]
    [InlineData(nameof(Environments.Production), "127.0.0.1", HttpStatusCode.NotFound, "not-found")]
    public async Task OpenApiIsRestrictedToLocalDevelopment(string environment, string peer, HttpStatusCode status, string code)
    {
        using var factory = new ProbeFactory(environment, peer);
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/openapi/v1.json");

        await AssertProblemAsync(response, status, code);
    }

    private static async Task AssertHealthyAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var property = Assert.Single(body.RootElement.EnumerateObject());
        Assert.Equal("status", property.Name);
        Assert.Equal("ok", property.Value.GetString());
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(code, body.RootElement.GetProperty("code").GetString());
        Assert.Equal(Assert.Single(response.Headers.GetValues("X-Correlation-ID")),
            body.RootElement.GetProperty("correlationId").GetString());
    }

    private sealed class ProbeFactory(string environment, string peer, IHealthCheck? database = null, string? allowedNetwork = null)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(environment);
            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                configuration.Sources.Clear();
                var settings = new Dictionary<string, string?>
                {
                    ["Database:ConnectionString"] = "Host=127.0.0.1;Port=1;Database=retailflow_test;Username=retailflow_test;Password=synthetic-probe-credential;Timeout=1",
                    ["Authentication:Authority"] = "https://identity.invalid",
                    ["Authentication:Audience"] = "retailflow-test"
                };
                if (allowedNetwork is not null)
                {
                    settings["Readiness:AllowedNetworks:0"] = allowedNetwork;
                }

                configuration.AddInMemoryCollection(settings);
            });

            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter>(new PeerAddressFilter(IPAddress.Parse(peer)));
                services.AddHealthChecks().AddCheck("broker", () => HealthCheckResult.Unhealthy(), tags: ["broker"]);
                if (database is not null)
                {
                    services.PostConfigure<HealthCheckServiceOptions>(options =>
                    {
                        var postgres = options.Registrations.Single(check => check.Name == "postgresql");
                        options.Registrations.Remove(postgres);
                        options.Registrations.Add(new HealthCheckRegistration(postgres.Name, _ => database,
                            postgres.FailureStatus, postgres.Tags, postgres.Timeout));
                    });
                }
            });
        }
    }

    private sealed class PeerAddressFilter(IPAddress peer) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((HttpContext context, RequestDelegate nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = peer;
                return nextMiddleware(context);
            });
            next(app);
        };
    }

    private sealed class ProbeCheck(HealthCheckResult result) : IHealthCheck
    {
        public int Calls { get; private set; }

        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(result);
        }
    }
}
