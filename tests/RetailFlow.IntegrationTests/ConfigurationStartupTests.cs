using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using RetailFlow.Infrastructure.Configuration;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed class ConfigurationStartupTests
{
    [Theory]
    [InlineData("Database:ConnectionString", null)]
    [InlineData("Database:ConnectionString", "")]
    [InlineData("Database:ConnectionString", "Host=database.invalid;Database=")]
    [InlineData("Database:ConnectionString", "Host=database.invalid;Database=retailflow_test;invalid-synthetic-segment")]
    [InlineData("Database:ConnectionString", "Host=database.invalid;Database=retailflow_test;Port=invalid-synthetic-port")]
    [InlineData("Database:ConnectionString", "Host=database.invalid;Database=retailflow_test;Include Error Detail=true")]
    [InlineData("Database:ConnectionString", "Host=database.invalid;Database=retailflow_test;Log Parameters=true")]
    [InlineData("Database:ConnectionString", "Host=database.invalid;Database=retailflow_test;Persist Security Info=true")]
    [InlineData("Authentication:Authority", null)]
    [InlineData("Authentication:Authority", "")]
    [InlineData("Authentication:Authority", "http://identity.invalid")]
    [InlineData("Authentication:Authority", "https://identity.invalid/?invalid-synthetic-query")]
    [InlineData("Authentication:Audience", null)]
    [InlineData("Authentication:Audience", " ")]
    [InlineData("Operations:ReservationLifetimeMinutes", "0")]
    [InlineData("Operations:ReservationLifetimeMinutes", "invalid-synthetic-number")]
    public async Task ApiHostRejectsInvalidConfigurationAtStartup(string key, string? value)
    {
        // A failing entry point can dispose its services before WebApplicationFactory
        // observes the startup exception. Own the host until the assertion completes.
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(CreateSettings(key, value));
        builder.Services.AddRetailFlowApiOptions(builder.Configuration);
        await using var host = builder.Build();

        var exception = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains(key, exception.Message);
        Assert.DoesNotContain("invalid-synthetic-", exception.ToString());
    }

    [Fact]
    public void ApiEntryPointLoadsRequiredOptionsBeforeTheFirstRequest()
    {
        // Exercise the real Program with valid settings to catch missing startup wiring.
        var loaded = new HashSet<Type>();
        using var factory = new WebApplicationFactory<Program>();
        using var configuredFactory = factory.WithWebHostBuilder(builder => builder
            .UseEnvironment("Testing")
            .ConfigureAppConfiguration((_, configuration) =>
            {
                configuration.Sources.Clear();
                configuration.AddInMemoryCollection(CreateSettings("Authentication:Audience", "retailflow-test"));
            })
            .ConfigureTestServices(services =>
            {
                services.PostConfigure<DatabaseOptions>(_ => loaded.Add(typeof(DatabaseOptions)));
                services.PostConfigure<AuthenticationOptions>(_ => loaded.Add(typeof(AuthenticationOptions)));
                services.PostConfigure<OperationalOptions>(_ => loaded.Add(typeof(OperationalOptions)));
            }));

        using var client = configuredFactory.CreateClient();

        Assert.Contains(typeof(DatabaseOptions), loaded);
        Assert.Contains(typeof(AuthenticationOptions), loaded);
        Assert.Contains(typeof(OperationalOptions), loaded);
    }

    [Theory]
    [InlineData("Database:ConnectionString", null)]
    [InlineData("Database:ConnectionString", "")]
    [InlineData("Messaging:ConnectionUri", null)]
    [InlineData("Messaging:ConnectionUri", "")]
    [InlineData("Messaging:ConnectionUri", "https://synthetic-user:invalid-synthetic-password@broker.invalid")]
    [InlineData("Messaging:ConnectionUri", "amqp:///invalid-synthetic-path")]
    [InlineData("Messaging:ConsumerPrefetch", "0")]
    [InlineData("Messaging:ConsumerPrefetch", "101")]
    [InlineData("Operations:ExpiryPollIntervalSeconds", "60")]
    [InlineData("Operations:ExpiryBatchSize", "0")]
    [InlineData("Operations:ExpiryBatchSize", "501")]
    [InlineData("Operations:OutboxBatchSize", "0")]
    [InlineData("Operations:OutboxBatchSize", "101")]
    [InlineData("Operations:OutboxBatchSize", "")]
    [InlineData("Operations:OutboxBatchSize", "2147483648")]
    [InlineData("Operations:OutboxPollIntervalSeconds", "0")]
    [InlineData("Operations:OutboxMaxAttempts", "51")]
    public async Task WorkerHostRejectsInvalidConfigurationAtStartup(string key, string? value)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(CreateSettings(key, value));
        builder.Services.AddRetailFlowWorkerOptions(builder.Configuration);
        using var host = builder.Build();

        var exception = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains(key, exception.Message);
        Assert.DoesNotContain("invalid-synthetic-", exception.ToString());
    }

    [Fact]
    public async Task WorkerHostResolvesOperationalDefaultsAndOverridesWithoutAuthenticationConfiguration()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        var settings = CreateSettings("Authentication:Authority", null);
        settings.Remove("Authentication:Audience");
        settings["Operations:OutboxBatchSize"] = "80";
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Services.AddRetailFlowWorkerOptions(builder.Configuration);
        using var host = builder.Build();

        await host.StartAsync();

        var operations = host.Services.GetRequiredService<IOptions<OperationalOptions>>().Value;
        Assert.Equal(15, operations.ReservationLifetimeMinutes);
        Assert.Equal(5, operations.ExpiryPollIntervalSeconds);
        Assert.Equal(50, operations.ExpiryBatchSize);
        Assert.Equal(80, operations.OutboxBatchSize);
        Assert.Equal(1, operations.OutboxPollIntervalSeconds);
        Assert.Equal(10, operations.OutboxMaxAttempts);

        var redis = host.Services.GetRequiredService<IOptions<RedisOptions>>().Value;
        Assert.False(redis.Enabled);
        Assert.Empty(redis.ConnectionString);

        await host.StopAsync();
    }

    [Fact]
    public async Task WorkerHostRejectsRedisOptInWithoutConnectionString()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(CreateSettings("Redis:Enabled", "true"));
        builder.Services.AddRetailFlowWorkerOptions(builder.Configuration);
        using var host = builder.Build();

        var exception = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());

        Assert.Contains("Redis:ConnectionString", exception.Message);
    }

    private static Dictionary<string, string?> CreateSettings(string key, string? value)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = "Host=database.invalid;Database=retailflow_test",
            ["Messaging:ConnectionUri"] = "amqp://broker.invalid",
            ["Authentication:Authority"] = "https://identity.invalid",
            ["Authentication:Audience"] = "retailflow-test"
        };
        if (value is null)
        {
            settings.Remove(key);
        }
        else
        {
            settings[key] = value;
        }

        return settings;
    }
}
