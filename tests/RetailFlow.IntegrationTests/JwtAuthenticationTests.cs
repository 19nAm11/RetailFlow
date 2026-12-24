using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed class JwtAuthenticationTests
{
    private const string Issuer = "https://identity.invalid/retailflow/";
    private const string Audience = "https://retailflow.invalid/api";
    private const string Subject = "signed-test-subject";
    private const string PrivateClaim = "synthetic-private-token-data";
    private const string KeyId = "fixture-signing-key";
    private const string ProtectedRoute = "/api/v1/test-authentication";

    [Fact]
    public async Task ValidTokenUsesDiscoveredSigningKeyAndPreservesIdentityClaims()
    {
        using var signingKey = RSA.Create(2048);
        using var api = new BearerApi(signingKey);
        using var client = api.CreateClient();
        var token = CreateToken(signingKey);
        using var response = await SendAsync(client, token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var identity = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(Subject, identity.RootElement.GetProperty("sub").GetString());
        Assert.Equal(Issuer, identity.RootElement.GetProperty("iss").GetString());
        Assert.False(identity.RootElement.GetProperty("savedToken").GetBoolean());
        Assert.Equal(new[] { Issuer + ".well-known/openid-configuration", Issuer + "keys" }, api.MetadataRequests);
        AssertNoTokenInLogs(api, token);
    }

    [Fact]
    public async Task MissingAuthorizationHeaderIsChallengedAndQueryTokenIsIgnored()
    {
        using var signingKey = RSA.Create(2048);
        using var api = new BearerApi(signingKey);
        using var client = api.CreateClient();
        using var missing = await SendAsync(client, token: null);
        await AssertUnauthorizedAsync(missing);

        var token = CreateToken(signingKey);
        using var inQuery = await client.GetAsync($"{ProtectedRoute}?access_token={token}");
        await AssertUnauthorizedAsync(inQuery);
        Assert.Empty(api.MetadataRequests);
        AssertNoTokenInLogs(api, token);
    }

    [Theory]
    [InlineData(TokenFault.Expired)]
    [InlineData(TokenFault.WrongAudience)]
    [InlineData(TokenFault.AudienceWithExtraSlash)]
    [InlineData(TokenFault.InvalidSignature)]
    [InlineData(TokenFault.WrongIssuer)]
    [InlineData(TokenFault.WrongDiscoveryIssuer)]
    [InlineData(TokenFault.MissingExpiration)]
    [InlineData(TokenFault.NotYetValid)]
    [InlineData(TokenFault.MissingSubject)]
    [InlineData(TokenFault.MissingIssuedAt)]
    [InlineData(TokenFault.FutureIssuedAt)]
    [InlineData(TokenFault.Unsigned)]
    [InlineData(TokenFault.WrongAlgorithm)]
    public async Task InvalidTokenReturnsGenericChallengeAndDoesNotLogToken(TokenFault fault)
    {
        using var signingKey = RSA.Create(2048);
        using var untrustedKey = fault == TokenFault.InvalidSignature ? RSA.Create(2048) : null;
        using var api = new BearerApi(signingKey,
            fault == TokenFault.WrongDiscoveryIssuer ? "https://other-identity.invalid/" : Issuer);
        using var client = api.CreateClient();
        var token = CreateToken(untrustedKey ?? signingKey, fault);
        using var response = await SendAsync(client, token);

        await AssertUnauthorizedAsync(response);
        AssertNoTokenInLogs(api, token);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ProtectedRoute);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await client.SendAsync(request);
    }

    private static async Task AssertUnauthorizedAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("Bearer", Assert.Single(response.Headers.WwwAuthenticate).ToString());
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("authentication-required", problem.RootElement.GetProperty("code").GetString());
        Assert.Equal("Supply valid credentials for this request.", problem.RootElement.GetProperty("detail").GetString());
        Assert.Equal(Assert.Single(response.Headers.GetValues("X-Correlation-ID")),
            problem.RootElement.GetProperty("correlationId").GetString());
    }

    private static void AssertNoTokenInLogs(BearerApi api, string token)
    {
        Assert.Contains(api.Logs, entry => entry.Contains("completed with", StringComparison.Ordinal));
        api.Structured.AssertAbsent(token, PrivateClaim);
        Assert.Contains(api.Structured.Records, row => row.GetProperty("Event").GetString() == "RequestCompleted");
        Assert.All(api.Logs, entry =>
        {
            Assert.False(entry.Contains(token, StringComparison.Ordinal), "The raw token was logged.");
            Assert.False(entry.Contains(PrivateClaim, StringComparison.Ordinal), "A private token claim was logged.");
        });
    }

    private static string CreateToken(RSA key, TokenFault? fault = null)
    {
        var now = DateTime.UtcNow;
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = fault == TokenFault.WrongIssuer ? Issuer.TrimEnd('/') : Issuer,
            Audience = fault switch
            {
                TokenFault.WrongAudience => "retailflow-spa-client",
                TokenFault.AudienceWithExtraSlash => Audience + "/",
                _ => Audience
            },
            Claims = new Dictionary<string, object> { [JwtRegisteredClaimNames.Jti] = PrivateClaim },
            Expires = fault switch
            {
                TokenFault.Expired => now.AddMinutes(-1),
                TokenFault.MissingExpiration => null,
                _ => now.AddMinutes(4)
            },
            NotBefore = fault == TokenFault.NotYetValid ? now.AddMinutes(1) : null,
            IssuedAt = fault switch
            {
                TokenFault.Expired => now.AddMinutes(-5),
                TokenFault.FutureIssuedAt => now.AddMinutes(1),
                TokenFault.MissingIssuedAt => null,
                _ => now.AddSeconds(-5)
            },
            SigningCredentials = fault == TokenFault.Unsigned ? null : new SigningCredentials(
                new RsaSecurityKey(key) { KeyId = KeyId },
                fault == TokenFault.WrongAlgorithm ? SecurityAlgorithms.RsaSha512 : SecurityAlgorithms.RsaSha256)
        };

        if (fault != TokenFault.MissingSubject)
        {
            descriptor.Claims[JwtRegisteredClaimNames.Sub] = Subject;
        }

        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(descriptor);
    }

    public enum TokenFault
    {
        Expired, WrongAudience, AudienceWithExtraSlash, InvalidSignature, WrongIssuer, WrongDiscoveryIssuer,
        MissingExpiration, NotYetValid, MissingSubject, MissingIssuedAt, FutureIssuedAt, Unsigned, WrongAlgorithm
    }

    private sealed class BearerApi(RSA signingKey, string discoveryIssuer = Issuer) : HttpsApiFactory
    {
        public ConcurrentQueue<string> Logs { get; } = new();
        public OperationalCapture Structured { get; } = new();
        public ConcurrentQueue<string> MetadataRequests { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(Environments.Production);
            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                configuration.Sources.Clear();
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Database:ConnectionString"] = "Host=database.invalid;Database=retailflow_test",
                    ["Authentication:Authority"] = Issuer,
                    ["Authentication:Audience"] = Audience
                });
            });
            builder.ConfigureLogging(logging => logging.ClearProviders().SetMinimumLevel(LogLevel.Trace)
                .AddProvider(new CapturingLoggerProvider(Logs)).AddProvider(Structured));
            builder.ConfigureTestServices(services =>
            {
                services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                    options.BackchannelHttpHandler = new OidcTestBackchannel(Issuer, discoveryIssuer, KeyId,
                        signingKey.ExportParameters(false), MetadataRequests));
                services.AddSingleton<IStartupFilter, ProtectedEndpointFilter>();
            });
        }
    }

    private sealed class ProtectedEndpointFilter : IStartupFilter
    {
        private static readonly Endpoint ProtectedEndpoint = new(async context =>
        {
            await context.Response.WriteAsJsonAsync(new
            {
                sub = context.User.FindFirst(JwtRegisteredClaimNames.Sub)?.Value,
                iss = context.User.FindFirst(JwtRegisteredClaimNames.Iss)?.Value,
                savedToken = await context.GetTokenAsync("access_token") is not null
            });
        }, new EndpointMetadataCollection(new AuthorizeAttribute()), nameof(ProtectedRoute));

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((HttpContext context, RequestDelegate continuePipeline) =>
            {
                if (context.Request.Path == ProtectedRoute)
                {
                    context.SetEndpoint(ProtectedEndpoint);
                }

                return continuePipeline(context);
            });
            next(app);
        };
    }

    private sealed class CapturingLoggerProvider(ConcurrentQueue<string> entries) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(entries);

        public void Dispose() { }

        private sealed class CapturingLogger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => messages.Enqueue($"{formatter(state, exception)} {exception}");
        }
    }
}
