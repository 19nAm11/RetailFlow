using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Infrastructure.Persistence.Entities;
using Xunit;

namespace RetailFlow.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
[Trait("Category", "PostgreSql")]
public sealed partial class ProductApiTests(PostgreSqlTestDatabase database)
{
    private const string Products = "/api/v1/products";
    private const string Issuer = "https://identity.invalid/product-creation/";
    private const string Audience = "retailflow-product-creation-tests";
    private const string AdminAcr = "urn:retailflow:acr:mfa";
    private static readonly ProductInput ValidInput = new("RF-301", "Travel mug", 19.25m, "Insulated", true);

    [Fact]
    public Task ProductCreateEditAndDeactivateRoundTripUpdatesTheCatalog() => RunAsync(async (db, api, ct) =>
    {
        var token = api.Token("admin");
        using var createBody = new StringContent("""
            {"sku":" mug-01 ","name":"Travel mug","description":"Insulated","unitPrice":9999999999.99}
            """, Encoding.UTF8, "application/json");
        using var created = await api.SendAsync(HttpMethod.Post, Products, createBody, token, ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var createdJson = JsonDocument.Parse(await created.Content.ReadAsStringAsync(ct));
        var id = createdJson.RootElement.GetProperty("id").GetGuid();
        Assert.Equal(Product.MaxUnitPrice, createdJson.RootElement.GetProperty("unitPrice").GetDecimal());
        Assert.True(createdJson.RootElement.GetProperty("isActive").GetBoolean());

        var path = $"{Products}/{id}";
        using var editBody = new StringContent("""
            {"name":"Travel tumbler","description":null,"unitPrice":0.10}
            """, Encoding.UTF8, "application/json");
        using var edited = await api.SendAsync(HttpMethod.Patch, path, editBody, token, ct);
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        using var editedJson = JsonDocument.Parse(await edited.Content.ReadAsStringAsync(ct));
        Assert.Equal(JsonValueKind.Null, editedJson.RootElement.GetProperty("description").ValueKind);
        Assert.Equal(0.10m, editedJson.RootElement.GetProperty("unitPrice").GetDecimal());

        using var deactivated = await api.SendAsync(HttpMethod.Patch, path,
            JsonContent.Create(new { isActive = false }), token, ct);
        Assert.Equal(HttpStatusCode.OK, deactivated.StatusCode);
        using var inactive = await api.SendAsync(HttpMethod.Get, $"{Products}?isActive=false&search=MUG-01", null, token, ct);
        Assert.Equal(HttpStatusCode.OK, inactive.StatusCode);
        using var inactiveJson = JsonDocument.Parse(await inactive.Content.ReadAsStringAsync(ct));
        var product = Assert.Single(inactiveJson.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal((id, "Travel tumbler", 0.10m, false),
            (product.GetProperty("id").GetGuid(), product.GetProperty("name").GetString(),
                product.GetProperty("unitPrice").GetDecimal(), product.GetProperty("isActive").GetBoolean()));

        using var active = await api.SendAsync(HttpMethod.Get, $"{Products}?isActive=true&search=MUG-01", null, token, ct);
        Assert.Equal(HttpStatusCode.OK, active.StatusCode);
        using var activeJson = JsonDocument.Parse(await active.Content.ReadAsStringAsync(ct));
        Assert.Empty(activeJson.RootElement.GetProperty("items").EnumerateArray());
        Assert.False((await db.Products.AsNoTracking().SingleAsync(ct)).IsActive);
    });

    [Fact]
    public Task AdminCreatesAnInactiveProductAndCanReadItsLocation() => RunAsync(async (db, api, ct) =>
    {
        var input = new ProductInput(" rf-301 ", " Travel mug ", Product.MaxUnitPrice, " Insulated ", false);
        using var response = await api.PostAsync(input, ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var body = json.RootElement;
        var id = body.GetProperty("id").GetGuid();
        var createdAt = body.GetProperty("createdAt").GetDateTime();
        Assert.NotEqual(Guid.Empty, id);
        Assert.Equal(DateTimeKind.Utc, createdAt.Kind);
        Assert.Equal(createdAt, body.GetProperty("updatedAt").GetDateTime());
        Assert.Equal("RF-301", body.GetProperty("sku").GetString());
        Assert.Equal("Travel mug", body.GetProperty("name").GetString());
        Assert.Equal("Insulated", body.GetProperty("description").GetString());
        Assert.Equal(Product.MaxUnitPrice, body.GetProperty("unitPrice").GetDecimal());
        Assert.Equal("USD", body.GetProperty("currency").GetString());
        Assert.False(body.GetProperty("isActive").GetBoolean());

        var product = await db.Products.AsNoTracking().SingleAsync(ct);
        Assert.Equal((id, "RF-301", "Travel mug", "Insulated", Product.MaxUnitPrice, "USD", false, createdAt),
            (product.Id, product.Sku, product.Name, product.Description, product.UnitPrice, product.Currency, product.IsActive,
                product.CreatedAtUtc));
        Assert.False(await db.Inventory.AnyAsync(ct));
        Assert.NotNull(response.Headers.Location);
        Assert.EndsWith($"{Products}/{id}", response.Headers.Location.ToString(), StringComparison.Ordinal);
        using var lookup = await api.SendAsync(HttpMethod.Get, response.Headers.Location.ToString(), null, api.Token("admin"), ct);
        Assert.Equal(HttpStatusCode.OK, lookup.StatusCode);
        using var lookupJson = JsonDocument.Parse(await lookup.Content.ReadAsStringAsync(ct));
        Assert.True(JsonElement.DeepEquals(body, lookupJson.RootElement));

        using var duplicate = await api.PostAsync(ValidInput, ct);
        using var conflict = await AssertProblemAsync(duplicate, HttpStatusCode.Conflict, "product-sku-conflict", ct);

        using var missing = await api.SendAsync(HttpMethod.Get, $"{Products}/{Guid.NewGuid()}", null, api.Token("admin"), ct);
        using var missingProblem = await AssertProblemAsync(missing, HttpStatusCode.NotFound, "not-found", ct);
    });

    [Fact]
    public Task OmittedOptionalFieldsDefaultAndConcurrentNormalizedSkusConflict() => RunAsync(async (db, api, ct) =>
    {
        var requests = await Task.WhenAll(
            api.PostAsync(new { sku = "RF-301", name = "Sample", unitPrice = 0m }, ct),
            api.PostAsync(new { sku = " rf-301 ", name = "Other", unitPrice = 0m, description = "   " }, ct));
        using var first = requests[0];
        using var second = requests[1];
        var created = Assert.Single(requests, response => response.StatusCode == HttpStatusCode.Created);
        var conflict = Assert.Single(requests, response => response.StatusCode == HttpStatusCode.Conflict);
        using var problem = await AssertProblemAsync(conflict, HttpStatusCode.Conflict, "product-sku-conflict", ct);
        using var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync(ct));
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("description").ValueKind);
        Assert.True(body.RootElement.GetProperty("isActive").GetBoolean());

        var product = await db.Products.AsNoTracking().SingleAsync(ct);
        Assert.Equal(("RF-301", 0m, true), (product.Sku, product.UnitPrice, product.IsActive));
        Assert.Null(product.Description);
    });

    [Fact]
    public Task InvalidProductValuesReturnFieldErrorsAndDoNotPersist() => RunAsync(async (db, api, ct) =>
    {
        var invalid = new (ProductInput Input, string Field)[]
        {
            (ValidInput with { Sku = "  " }, "sku"),
            (ValidInput with { Sku = "RF\n301" }, "sku"),
            (ValidInput with { Sku = new string('S', Product.MaxSkuLength + 1) }, "sku"),
            (ValidInput with { Name = "  " }, "name"),
            (ValidInput with { Name = new string('N', Product.MaxNameLength + 1) }, "name"),
            (ValidInput with { Description = new string('D', Product.MaxDescriptionLength + 1) }, "description"),
            (ValidInput with { Description = "bad\0description" }, "description"),
            (ValidInput with { UnitPrice = -0.01m }, "unitPrice"),
            (ValidInput with { UnitPrice = 1.001m }, "unitPrice"),
            (ValidInput with { UnitPrice = Product.MaxUnitPrice + 0.01m }, "unitPrice")
        };

        foreach (var (input, field) in invalid)
        {
            using var response = await api.PostAsync(input, ct);
            using var problem = await AssertProblemAsync(response, HttpStatusCode.BadRequest, "validation-failed", ct);
            Assert.Single(problem.RootElement.GetProperty("errors").GetProperty(field).EnumerateArray());
        }

        Assert.False(await db.Products.AnyAsync(ct));
    });

    [Fact]
    public Task InvalidJsonFieldsReturnBadRequestAndDoNotPersist() => RunAsync(async (db, api, ct) =>
    {
        string[] invalid =
        [
            """{"sku":"RF-301","name":"Mug"}""",
            """{"name":"Mug","unitPrice":1}""",
            """{"sku":"RF-301","unitPrice":1}""",
            """{"sku":"RF-301","name":"Mug","unitPrice":"1.00"}""",
            """{"sku":"RF-301","name":"Mug","unitPrice":null}""",
            """{"sku":"RF-301","name":"Mug","unitPrice":1,"isActive":"false"}""",
            """{"sku":"RF-301","name":"Mug","unitPrice":1,"isActive":0}""",
            """{"sku":"RF-301","name":"Mug","unitPrice":1,"isActive":null}""",
            """{"sku":"RF-301","name":"Mug","unitPrice":1,"currency":"EUR"}"""
        ];

        foreach (var body in invalid)
        {
            using var response = await api.SendAsync(HttpMethod.Post, Products,
                new StringContent(body, Encoding.UTF8, "application/json"), api.Token("admin"), ct);
            using var problem = await AssertProblemAsync(response, HttpStatusCode.BadRequest, "validation-failed", ct);
        }

        Assert.False(await db.Products.AnyAsync(ct));
    });

    [Fact]
    public Task ProductCreationRequiresAnEnabledAdminWithMfa() => RunAsync(async (db, api, ct) =>
    {
        var timestamp = DateTime.UtcNow;
        var store = new Store(Guid.NewGuid(), "TEST", "Test Store", "Tampa", null, "US", timestamp);
        db.Stores.Add(store);
        foreach (var role in new[] { "manager", "associate", "viewer" })
        {
            var account = Account(role);
            db.UserAccounts.Add(account);
            db.StoreMemberships.Add(new StoreMembership { UserId = account.Id, StoreId = store.Id, Role = role, GrantedAt = timestamp });
        }

        var disabled = Account("disabled-admin", isAdmin: true);
        disabled.DisabledAt = disabled.CreatedAt;
        db.UserAccounts.Add(disabled);
        await db.SaveChangesAsync(ct);

        using var anonymous = await api.SendAsync(HttpMethod.Post, Products, JsonContent.Create(ValidInput), null, ct);
        using var unsignedProblem = await AssertProblemAsync(anonymous, HttpStatusCode.Unauthorized, "authentication-required", ct);
        foreach (var (subject, mfa) in new[] { ("manager", true), ("associate", true), ("viewer", true),
                     ("disabled-admin", true), ("admin", false) })
        {
            using var response = await api.SendAsync(HttpMethod.Post, Products, JsonContent.Create(ValidInput), api.Token(subject, mfa), ct);
            using var problem = await AssertProblemAsync(response, HttpStatusCode.Forbidden, "forbidden", ct);
        }

        using var restrictedRead = await api.SendAsync(HttpMethod.Get, $"{Products}/{Guid.NewGuid()}", null, api.Token("viewer"), ct);
        using var readProblem = await AssertProblemAsync(restrictedRead, HttpStatusCode.Forbidden, "forbidden", ct);
        Assert.False(await db.Products.AnyAsync(ct));
    });

    private Task RunAsync(Func<RetailFlowDbContext, ProductApi, CancellationToken, Task> test, DbCommandInterceptor? sqlObserver = null) =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync(ct);
            db.UserAccounts.Add(Account("admin", isAdmin: true));
            await db.SaveChangesAsync(ct);

            using var rsa = RSA.Create(2048);
            var signingKey = new RsaSecurityKey(rsa) { KeyId = "product-creation-test-key" };
            using var host = new WebApplicationFactory<Program>();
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
                builder.ConfigureTestServices(services =>
                {
                    services.AddDataProtection().UseEphemeralDataProtectionProvider();
                    services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, bearer =>
                        bearer.BackchannelHttpHandler = new OidcTestBackchannel(Issuer, Issuer, signingKey.KeyId, rsa.ExportParameters(false)));
                    if (sqlObserver is not null)
                    {
                        services.ConfigureDbContext<RetailFlowDbContext>(optionsBuilder => optionsBuilder.AddInterceptors(sqlObserver));
                    }
                });
            });
            using var client = factory.CreateClient();
            await test(db, new ProductApi(client, signingKey), ct);
        });

    private static UserAccount Account(string subject, bool isAdmin = false) => new()
    {
        Id = Guid.NewGuid(),
        IdentityIssuer = Issuer,
        IdentitySubject = subject,
        IsAdmin = isAdmin,
        CreatedAt = DateTime.UtcNow
    };

    private static async Task<JsonDocument> AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code,
        CancellationToken ct)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        Assert.Equal(code, problem.RootElement.GetProperty("code").GetString());
        Assert.Equal(Assert.Single(response.Headers.GetValues("X-Correlation-ID")), problem.RootElement.GetProperty("correlationId").GetString());
        return problem;
    }

    private sealed record ProductInput(string Sku, string Name, decimal UnitPrice, string? Description, bool IsActive);

    private sealed class ProductApi(HttpClient client, RsaSecurityKey key)
    {
        public string Token(string subject, bool mfa = true) => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            Claims = new Dictionary<string, object> { ["sub"] = subject, ["roles"] = "admin", ["acr"] = mfa ? AdminAcr : "0" },
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256)
        });

        public Task<HttpResponseMessage> PostAsync(object input, CancellationToken ct) =>
            SendAsync(HttpMethod.Post, Products, JsonContent.Create(input), Token("admin"), ct);

        public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content, string? token, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(method, path) { Content = content };
            if (token is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            return await client.SendAsync(request, ct);
        }
    }
}
