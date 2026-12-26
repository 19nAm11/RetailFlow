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
    [InlineData("Authentication:Authority", " https://identity.invalid")]
    [InlineData("Authentication:Authority", "https://identity.invalid/?invalid-synthetic-query")]
    [InlineData("Authentication:Audience", null)]
    [InlineData("Authentication:Audience", " ")]
    [InlineData("Authentication:Audience", "retailflow-test ")]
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
    [InlineData("Messaging:ConnectionUri", "amqp://broker.invalid:0")]
    [InlineData("Messaging:ConnectionUri", "amqp://broker.invalid/test/child")]
    [InlineData("Messaging:ConnectionUri", "amqp://broker.invalid/test?invalid-synthetic-option=true")]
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

    [Theory]
    [InlineData("CONTAINER_APP_NAME", "retailflow-fixture", "Deployment:Profile")]
    [InlineData("CONTAINER_APP_JOB_NAME", "retailflow-fixture", "Deployment:Profile")]
    [InlineData("Deployment:Profile", "invalid-synthetic-profile", "Deployment:Profile")]
    public void RejectsUnknownOrMissingAzureProfile(string key, string value, string expected)
    {
        var builder = NewProductionBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [key] = value });
        var exception = Assert.Throws<OptionsValidationException>(() => DeploymentConfiguration.Read(builder.Configuration, builder.Environment));
        Assert.Contains(expected, exception.Message);
        Assert.DoesNotContain("invalid-synthetic-", exception.ToString());
    }

    [Fact]
    public void HostedProfileRequiresProductionAndItsDatabaseHost()
    {
        var builder = NewProductionBuilder();
        builder.Configuration["Deployment:Profile"] = "staging";
        var exception = Assert.Throws<OptionsValidationException>(() => DeploymentConfiguration.Read(builder.Configuration, builder.Environment));
        Assert.Contains("Deployment:PostgresHost", exception.Message);

        builder.Environment.EnvironmentName = Environments.Development;
        exception = Assert.Throws<OptionsValidationException>(() => DeploymentConfiguration.Read(builder.Configuration, builder.Environment));
        Assert.Contains("Production", exception.Message);
    }

    [Theory]
    [InlineData(true, "Database:ConnectionString", "Host=stage-fixture.postgres.database.azure.com;Database=retailflow;Username=retailflow_api;Password=invalid-synthetic-value;SSL Mode=Require")]
    [InlineData(true, "Database:ConnectionString", "Host=other-fixture.postgres.database.azure.com;Database=retailflow;Username=retailflow_api;Password=invalid-synthetic-value;SSL Mode=VerifyFull")]
    [InlineData(true, "Database:ConnectionString", "Host=stage-fixture.postgres.database.azure.com;Database=retailflow;Username=rf_pg_operator;Password=invalid-synthetic-value;SSL Mode=VerifyFull")]
    [InlineData(true, "Database:ConnectionString", "Host=stage-fixture.postgres.database.azure.com;Database=retailflow;Username=retailflow_api;SSL Mode=VerifyFull")]
    [InlineData(true, "Authentication:Authority", "https://identity.invalid/")]
    [InlineData(true, "Authentication:Authority", "https://stage.example.com")]
    [InlineData(false, "Messaging:ConnectionUri", "amqp://stage-worker:invalid-synthetic-value@broker.example.com/retailflow-stage")]
    [InlineData(false, "Messaging:ConnectionUri", "amqps://guest:invalid-synthetic-value@broker.example.com/retailflow-stage")]
    [InlineData(false, "Messaging:ConnectionUri", "amqps://stage-worker:invalid-synthetic-value@broker.example.com/%2F")]
    [InlineData(false, "Messaging:ConnectionUri", "amqps://broker.example.com/retailflow-stage")]
    public async Task HostedOptionsRejectUnsafeBindings(bool api, string key, string value)
    {
        var builder = NewProductionBuilder();
        var settings = CreateHostedSettings(api ? "retailflow_api" : "retailflow_worker");
        settings[key] = value;
        builder.Configuration.AddInMemoryCollection(settings);
        var deployment = DeploymentConfiguration.Read(builder.Configuration, builder.Environment);
        if (api) builder.Services.AddRetailFlowApiOptions(builder.Configuration, deployment);
        else builder.Services.AddRetailFlowWorkerOptions(builder.Configuration, deployment);
        using var host = builder.Build();

        var exception = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
        Assert.Contains(key, exception.Message);
        Assert.DoesNotContain("invalid-synthetic-", exception.ToString());
    }

    [Theory]
    [InlineData("staging", "retailflow_api")]
    [InlineData("demo", "retailflow_api")]
    [InlineData("staging", "retailflow_worker")]
    [InlineData("staging", "retailflow_recovery")]
    [InlineData("staging", "retailflow_rebuild")]
    public async Task HostedOptionsAcceptTheDedicatedLogins(string profile, string databaseUser)
    {
        var builder = NewProductionBuilder();
        var settings = CreateHostedSettings(databaseUser);
        settings["Deployment:Profile"] = profile;
        builder.Configuration.AddInMemoryCollection(settings);
        var deployment = DeploymentConfiguration.Read(builder.Configuration, builder.Environment);
        switch (databaseUser)
        {
            case "retailflow_api": builder.Services.AddRetailFlowApiOptions(builder.Configuration, deployment); break;
            case "retailflow_rebuild": builder.Services.AddRetailFlowMaintenanceOptions(builder.Configuration, deployment); break;
            default: builder.Services.AddRetailFlowWorkerOptions(builder.Configuration, deployment, recoverEvent: databaseUser == "retailflow_recovery"); break;
        }

        using var host = builder.Build();
        await host.StartAsync();
        await host.StopAsync();
    }

    private static HostApplicationBuilder NewProductionBuilder() => Host.CreateApplicationBuilder(
        new HostApplicationBuilderSettings { DisableDefaults = true, EnvironmentName = Environments.Production });

    private static Dictionary<string, string?> CreateHostedSettings(string databaseUser) => new()
    {
        ["Deployment:Profile"] = "staging",
        ["Deployment:PostgresHost"] = "stage-fixture.postgres.database.azure.com",
        ["Database:ConnectionString"] = $"Host=stage-fixture.postgres.database.azure.com;Database=retailflow;Username={databaseUser};Password=test-only;SSL Mode=VerifyFull",
        ["Authentication:Authority"] = "https://stage.example.com/",
        ["Authentication:Audience"] = "retailflow-stage",
        ["Messaging:ConnectionUri"] = "amqps://stage-worker:test-only@broker.example.com/retailflow-stage"
    };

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
