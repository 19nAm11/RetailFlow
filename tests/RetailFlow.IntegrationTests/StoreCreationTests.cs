using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using RetailFlow.Application.Stores;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Infrastructure.Persistence.Entities;
using Xunit;

namespace RetailFlow.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
[Trait("Category", "PostgreSql")]
public sealed class StoreCreationTests(PostgreSqlTestDatabase database)
{
    private const string Stores = "/api/v1/stores";
    private const string Issuer = "https://identity.invalid/store-creation/";
    private const string Audience = "retailflow-store-creation-tests";
    private const string KeyId = "store-creation-test-key";
    private const string AdminAcr = "urn:retailflow:acr:mfa";
    private static readonly StoreInput ValidInput = new("RF-201", "Tampa Store", "Tampa", "US", "FL");

    [Fact]
    public Task AdminCreatesNormalizedStoreWithAResolvableLocationAndStructuredLog() => RunAsync(async (db, api, admin, ct) =>
    {
        var token = api.Token(admin.IdentitySubject, mfa: true);
        var input = new StoreInput(" rf-201 ", " Tampa Store ", " Tampa ", " us ", " FL ");
        using var response = await api.CreateAsync(input, token, ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.NotNull(response.Headers.Location);

        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var body = payload.RootElement;
        var storeId = body.GetProperty("id").GetGuid();
        Assert.NotEqual(Guid.Empty, storeId);
        Assert.Equal("RF-201", body.GetProperty("code").GetString());
        Assert.Equal("Tampa Store", body.GetProperty("name").GetString());
        Assert.Equal("Tampa", body.GetProperty("city").GetString());
        Assert.Equal("FL", body.GetProperty("region").GetString());
        Assert.Equal("US", body.GetProperty("countryCode").GetString());
        Assert.True(body.GetProperty("isActive").GetBoolean());
        Assert.Equal(body.GetProperty("createdAt").GetDateTime(), body.GetProperty("updatedAt").GetDateTime());

        var store = await db.Stores.AsNoTracking().SingleAsync(ct);
        Assert.Equal((storeId, "RF-201", "Tampa Store", "Tampa", "FL", "US", true),
            (store.Id, store.Code, store.Name, store.City, store.Region, store.CountryCode, store.IsActive));
        Assert.EndsWith($"{Stores}/{storeId}", response.Headers.Location.ToString(), StringComparison.Ordinal);
        using var lookup = await api.GetAsync(response.Headers.Location, token, ct);
        Assert.Equal(HttpStatusCode.OK, lookup.StatusCode);

        var logged = Assert.Single(api.Logs);
        Assert.Equal(storeId, logged["StoreId"]);
        Assert.Equal(store.Code, logged["StoreCode"]);
        Assert.Equal(admin.Id, logged["ActorUserId"]);
    });

    [Fact]
    public Task ConcurrentEquivalentCodesProduceOneStoreAndAnExplicitConflict() => RunAsync(async (db, api, admin, ct) =>
    {
        var token = api.Token(admin.IdentitySubject, mfa: true);
        var results = await Task.WhenAll(api.CreateAsync(ValidInput with { Region = null }, token, ct),
            api.CreateAsync(ValidInput with { Code = "  rf-201 ", Name = "Other name", Region = "  " }, token, ct));
        using var first = results[0];
        using var second = results[1];
        Assert.Single(results, response => response.StatusCode == HttpStatusCode.Created);
        var conflict = Assert.Single(results, response => response.StatusCode == HttpStatusCode.Conflict);
        using var problem = await AssertProblemAsync(conflict, HttpStatusCode.Conflict, "store-code-conflict", ct);
        Assert.Equal("A store with this code already exists.", problem.RootElement.GetProperty("detail").GetString());

        var store = await db.Stores.AsNoTracking().SingleAsync(ct);
        Assert.Equal("RF-201", store.Code);
        Assert.Null(store.Region);
        Assert.Single(api.Logs);
    });

    [Fact]
    public Task DomainValidationProducesFieldErrorsWithoutPersistingStores() => RunAsync(async (db, api, admin, ct) =>
    {
        var token = api.Token(admin.IdentitySubject, mfa: true);
        var invalid = new (StoreInput Input, string Field)[]
        {
            (ValidInput with { Code = "-north" }, "code"),
            (ValidInput with { Name = " " }, "name"),
            (ValidInput with { City = new string('x', 101) }, "city"),
            (ValidInput with { Region = "a\0b" }, "region"),
            (ValidInput with { CountryCode = "USA" }, "countryCode")
        };

        foreach (var (input, field) in invalid)
        {
            using var response = await api.CreateAsync(input, token, ct);
            using var problem = await AssertProblemAsync(response, HttpStatusCode.BadRequest, "validation-failed", ct);
            Assert.Single(problem.RootElement.GetProperty("errors").GetProperty(field).EnumerateArray());
        }

        Assert.False(await db.Stores.AnyAsync(ct));
        Assert.Empty(api.Logs);
    });

    [Fact]
    public Task StoreCreationRequiresAnAuthenticatedAdminWithMfa() => RunAsync(async (db, api, admin, ct) =>
    {
        var staff = User("store-staff", isAdmin: false);
        db.UserAccounts.Add(staff);
        await db.SaveChangesAsync(ct);

        using var anonymous = await api.CreateAsync(ValidInput, null, ct);
        using var unsignedProblem = await AssertProblemAsync(anonymous, HttpStatusCode.Unauthorized, "authentication-required", ct);
        using var staffResponse = await api.CreateAsync(ValidInput, api.Token(staff.IdentitySubject, mfa: true), ct);
        using var staffProblem = await AssertProblemAsync(staffResponse, HttpStatusCode.Forbidden, "forbidden", ct);
        using var noMfa = await api.CreateAsync(ValidInput, api.Token(admin.IdentitySubject, mfa: false), ct);
        using var noMfaProblem = await AssertProblemAsync(noMfa, HttpStatusCode.Forbidden, "forbidden", ct);

        Assert.False(await db.Stores.AnyAsync(ct));
        Assert.Empty(api.Logs);
    });

    private Task RunAsync(Func<RetailFlowDbContext, StoreApi, UserAccount, CancellationToken, Task> test) =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync(ct);
            var admin = User("local-admin", isAdmin: true);
            db.UserAccounts.Add(admin);
            await db.SaveChangesAsync(ct);

            using var signingKey = RSA.Create(2048);
            using var host = new WebApplicationFactory<Program>();
            var logs = new ConcurrentQueue<IReadOnlyDictionary<string, object?>>();
            using var factory = host.WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment(Environments.Production);
                builder.ConfigureAppConfiguration((_, configuration) =>
                {
                    configuration.Sources.Clear();
                    configuration.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Database:ConnectionString"] = db.Database.GetConnectionString(),
                        ["Authentication:Authority"] = Issuer,
                        ["Authentication:Audience"] = Audience,
                        ["Authentication:AdminMfaAcr"] = AdminAcr
                    });
                });
                builder.ConfigureLogging(logging => logging.AddProvider(new StoreLogProvider(logs)));
                builder.ConfigureTestServices(services =>
                    services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, bearer =>
                        bearer.BackchannelHttpHandler = new OidcTestBackchannel(Issuer, Issuer, KeyId, signingKey.ExportParameters(false))));
            });
            using var client = factory.CreateClient();
            await test(db, new StoreApi(client, new RsaSecurityKey(signingKey) { KeyId = KeyId }, logs), admin, ct);
        });

    private static UserAccount User(string subject, bool isAdmin) => new()
    {
        Id = Guid.NewGuid(),
        IdentityIssuer = Issuer,
        IdentitySubject = subject,
        IsAdmin = isAdmin,
        CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
    };

    private static async Task<JsonDocument> AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code,
        CancellationToken ct)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        Assert.Equal(code, problem.RootElement.GetProperty("code").GetString());
        Assert.Equal((int)status, problem.RootElement.GetProperty("status").GetInt32());
        Assert.Equal(Assert.Single(response.Headers.GetValues("X-Correlation-ID")), problem.RootElement.GetProperty("correlationId").GetString());
        return problem;
    }

    private sealed record StoreInput(string Code, string Name, string City, string CountryCode, string? Region);

    private sealed class StoreApi(HttpClient client, RsaSecurityKey key, ConcurrentQueue<IReadOnlyDictionary<string, object?>> logs)
    {
        public IEnumerable<IReadOnlyDictionary<string, object?>> Logs => logs;

        public string Token(string subject, bool mfa) => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            Claims = new Dictionary<string, object> { ["sub"] = subject, ["roles"] = "admin", ["acr"] = mfa ? AdminAcr : "0" },
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256)
        });

        public Task<HttpResponseMessage> CreateAsync(StoreInput input, string? token, CancellationToken ct) =>
            SendAsync(new HttpRequestMessage(HttpMethod.Post, Stores) { Content = JsonContent.Create(input) }, token, ct);

        public Task<HttpResponseMessage> GetAsync(Uri location, string token, CancellationToken ct) =>
            SendAsync(new HttpRequestMessage(HttpMethod.Get, location), token, ct);

        private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, string? token, CancellationToken ct)
        {
            using (request)
            {
                if (token is not null)
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                }

                return await client.SendAsync(request, ct);
            }
        }
    }

    private sealed class StoreLogProvider(ConcurrentQueue<IReadOnlyDictionary<string, object?>> logs) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new StoreLogger(logs, categoryName == typeof(CreateStore).FullName);

        public void Dispose() { }

        private sealed class StoreLogger(ConcurrentQueue<IReadOnlyDictionary<string, object?>> logs, bool capture) : ILogger
        {
            public bool IsEnabled(LogLevel logLevel) => capture && logLevel == LogLevel.Information;

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel) && state is IEnumerable<KeyValuePair<string, object?>> properties)
                {
                    logs.Enqueue(properties.ToDictionary());
                }
            }
        }
    }
}
