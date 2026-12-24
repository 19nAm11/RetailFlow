using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RetailFlow.Infrastructure.Configuration;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed class LivenessTests
{
    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "redis.invalid:6379")]
    public async Task GetLivenessReturnsOkWithoutRedisConnection(bool redisEnabled, string redisConnectionString)
    {
        using var factory = new WebApplicationFactory<Program>();
        using var configuredFactory = factory.WithWebHostBuilder(builder => builder
            .UseEnvironment("Testing")
            .ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Database:ConnectionString"] = "Host=database.invalid;Database=retailflow_test",
                    ["Authentication:Authority"] = "https://identity.invalid",
                    ["Authentication:Audience"] = "retailflow-test",
                    ["Redis:Enabled"] = redisEnabled.ToString(),
                    ["Redis:ConnectionString"] = redisConnectionString,
                    ["Redis:CatalogNamespace"] = "retailflow-liveness-test"
                })));
        using var client = configuredFactory.CreateClient(new() { BaseAddress = HttpsApiFactory.Address });
        using var response = await client.GetAsync("/api/v1/health/live");

        var redis = configuredFactory.Services.GetRequiredService<IOptions<RedisOptions>>().Value;
        Assert.Equal(redisEnabled, redis.Enabled);
        Assert.Equal(redisConnectionString, redis.ConnectionString);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("ok", body.RootElement.GetProperty("status").GetString());
    }
}
