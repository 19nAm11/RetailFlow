using System.Net;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class HealthAndOpenApiTests
{
    [Fact]
    public async Task HealthProbesIgnoreBearerDiscoveryAndNeverCacheReplies()
    {
        var database = new ProbeCheck(HealthCheckResult.Healthy());
        using var factory = new ProbeFactory(Environments.Development, "127.0.0.1", database);
        var authenticationAttempts = 0;
        using var configured = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                var original = options.Events.OnMessageReceived;
                options.Events.OnMessageReceived = async context =>
                {
                    await original(context);
                    if (context.Result is null)
                    {
                        Interlocked.Increment(ref authenticationAttempts);
                        context.NoResult();
                    }
                };
            })));
        using var client = configured.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "synthetic-probe-marker");
        foreach (var path in new[] { "/health/live", "/api/v1/health/live", "/health/ready", "/api/v1/health/ready" })
        {
            using var response = await client.GetAsync(path);
            await AssertHealthyAsync(response);
            Assert.True(response.Headers.CacheControl?.NoStore);
        }
        Assert.Equal(0, authenticationAttempts);
        Assert.Equal(2, database.Calls);

        using var business = await client.GetAsync("/api/v1/orders");
        Assert.Equal(HttpStatusCode.Unauthorized, business.StatusCode);
        Assert.Equal(1, authenticationAttempts);
    }

    [Fact]
    public async Task ReadinessFailsClosedIfTheRequiredDatabaseRegistrationDisappears()
    {
        using var factory = new ProbeFactory(Environments.Development, "::1");
        using var configured = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.PostConfigure<HealthCheckServiceOptions>(options => options.Registrations.Clear())));
        using var client = configured.CreateClient();
        using var response = await client.GetAsync("/health/ready");
        await AssertProblemAsync(response, HttpStatusCode.ServiceUnavailable, "service-unavailable");
        using var live = await client.GetAsync("/health/live");
        await AssertHealthyAsync(live);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ReadinessRejectsStartingAndDrainingHostsBeforeCheckingDependencies(bool started, bool stopping)
    {
        var database = new ProbeCheck(HealthCheckResult.Healthy());
        using var factory = new ProbeFactory(Environments.Development, "::1", database);
        using var scope = factory.Services.CreateScope();
        // Exercise the real pipeline with request-local lifecycle signals. Stopping TestServer disposes its services.
        var services = new ProbeLifetime(scope.ServiceProvider, started, stopping);
        foreach (var path in new[] { "/api/v1/health/ready", "/api/v1/health/live" })
        {
            var response = await factory.Server.SendAsync(context =>
            {
                context.RequestServices = services;
                context.Request.Scheme = "https";
                context.Request.Method = "GET";
                context.Request.Path = path;
            });
            Assert.Equal(path.EndsWith("/ready", StringComparison.Ordinal) ? 503 : 200, response.Response.StatusCode);
        }
        Assert.Equal(0, database.Calls);
    }

    private sealed class ProbeLifetime(IServiceProvider services, bool started, bool stopping) : IServiceProvider, IHostApplicationLifetime
    {
        public object? GetService(Type type) => type == typeof(IHostApplicationLifetime) ? this : services.GetService(type);
        public CancellationToken ApplicationStarted => new(started);
        public CancellationToken ApplicationStopping => new(stopping);
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => throw new NotSupportedException();
    }

    [Fact]
    public async Task ReadinessTimeoutCancelsTheProbeAndLeavesLivenessResponsive()
    {
        var slow = new DelayedCheck();
        using var factory = new ProbeFactory(Environments.Development, "::1", slow);
        using var client = factory.CreateClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var pending = client.GetAsync("/health/ready", deadline.Token);
        await slow.Entered.Task.WaitAsync(deadline.Token);
        using var live = await client.GetAsync("/health/live", deadline.Token);
        await AssertHealthyAsync(live);
        using var ready = await pending;
        await AssertProblemAsync(ready, HttpStatusCode.ServiceUnavailable, "service-unavailable");
        Assert.True(slow.Cancelled);
    }

    private sealed class DelayedCheck : IHealthCheck
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Cancelled { get; private set; }

        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return HealthCheckResult.Healthy();
            }
            finally
            {
                Cancelled = cancellationToken.IsCancellationRequested;
            }
        }
    }
}
