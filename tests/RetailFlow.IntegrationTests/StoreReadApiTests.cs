using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using RetailFlow.Application.Access;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Infrastructure.Persistence.Entities;
using Xunit;

namespace RetailFlow.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
[Trait("Category", "PostgreSql")]
public sealed class StoreReadApiTests(PostgreSqlTestDatabase database)
{
    private const string Stores = "/api/v1/stores";
    private const string Issuer = "https://identity.invalid/store-directory/";
    private const string Audience = "retailflow-store-directory-tests";
    private const string KeyId = "store-directory-test-key";
    private const string AdminAcr = "urn:retailflow:acr:mfa";
    private static readonly DateTime CreatedAt = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public Task EmptyDirectoryAndUnmatchedExactFiltersReturnEmptyPages() => RunAsync(async (db, api, admin, ct) =>
    {
        var token = api.Token(admin.IdentitySubject, mfa: true);
        var empty = await api.PageAsync(Stores, token, ct);
        Assert.Empty(empty.Items);
        Assert.Null(empty.NextCursor);

        var north = MakeStore("RF-NORTH");
        db.Stores.AddRange(north, MakeStore("RF-SOUTH"));
        await db.SaveChangesAsync(ct);

        var filtered = await api.PageAsync($"{Stores}?code=%20rf-north%20&sort=-code", token, ct);
        Assert.Equal(north.Id, Assert.Single(filtered.Items).Id);
        Assert.Null(filtered.NextCursor);
        var noExactMatch = await api.PageAsync($"{Stores}?code=RF", token, ct);
        Assert.Empty(noExactMatch.Items);
        Assert.Null(noExactMatch.NextCursor);
    });

    [Fact]
    public Task BoundedKeysetPaginationFollowsUniqueStoreCodeInBothDirections() => RunAsync(async (db, api, admin, ct) =>
    {
        var codes = Enumerable.Range(1, 105).Select(number => $"RF-{number:D3}").ToArray();
        db.Stores.AddRange(codes.Reverse().Select(code => MakeStore(code)));
        await db.SaveChangesAsync(ct);
        var token = api.Token(admin.IdentitySubject, mfa: true);

        var first = await api.PageAsync(Stores, token, ct);
        Assert.Equal(codes.Take(25), first.Items.Select(store => store.Code));
        Assert.NotNull(first.NextCursor);
        var second = await api.PageAsync(WithCursor(Stores, first.NextCursor), token, ct);
        Assert.Equal(codes.Skip(25).Take(25), second.Items.Select(store => store.Code));

        const string descending = Stores + "?sort=-code&limit=100";
        var descendingFirst = await api.PageAsync(descending, token, ct);
        Assert.Equal(codes.Reverse().Take(100), descendingFirst.Items.Select(store => store.Code));
        Assert.NotNull(descendingFirst.NextCursor);

        db.Stores.Add(MakeStore("RF-106"));
        await db.SaveChangesAsync(ct);
        var last = await api.PageAsync(WithCursor(descending, descendingFirst.NextCursor), token, ct);
        Assert.Equal(codes.Reverse().Skip(100), last.Items.Select(store => store.Code));
        Assert.Null(last.NextCursor);
    });

    [Fact]
    public Task SearchAndStatusFilterBeforePaginationAndKeepStoreVisibility() => RunAsync(async (db, api, admin, ct) =>
    {
        var north = new Store(Guid.NewGuid(), "RF_NORTH", "North Market", "Tampa", "FL", "US", CreatedAt);
        var east = new Store(Guid.NewGuid(), "RF-EAST", "East Market", "Miami", null, "US", CreatedAt);
        var closed = new Store(Guid.NewGuid(), "RF-CLOSED", "Former Market", "Tampa", "FL", "US", CreatedAt);
        closed.SetActive(false, CreatedAt.AddMinutes(1));
        var viewer = User("directory-viewer");
        db.AddRange(north, east, closed, viewer, Grant(viewer, north, StoreRoles.Viewer), Grant(viewer, closed, StoreRoles.Viewer));
        await db.SaveChangesAsync(ct);

        var adminToken = api.Token(admin.IdentitySubject, mfa: true);
        const string active = Stores + "?search=%20marKET%20&isActive=true&limit=1";
        var first = await api.PageAsync(active, adminToken, ct);
        Assert.Equal(east.Id, Assert.Single(first.Items).Id);
        Assert.NotNull(first.NextCursor);
        var second = await api.PageAsync(WithCursor(active, first.NextCursor), adminToken, ct);
        Assert.Equal(north.Id, Assert.Single(second.Items).Id);
        Assert.Null(second.NextCursor);
        foreach (var filter in new[] { active.Replace("true", "false"), active.Replace("%20marKET%20", "Tampa") })
        {
            using var staleCursor = await api.GetAsync(WithCursor(filter, first.NextCursor), adminToken, ct);
            await AssertProblemAsync(staleCursor, HttpStatusCode.BadRequest, "invalid-cursor", ct);
        }

        var inactive = await api.PageAsync(Stores + "?search=tampa&isActive=false", adminToken, ct);
        Assert.False(Assert.Single(inactive.Items).IsActive);
        using var details = await api.GetAsync($"{Stores}/{closed.Id}", adminToken, ct);
        var historical = Assert.IsType<StoreDetails>(await details.Content.ReadFromJsonAsync<StoreDetails>(cancellationToken: ct));
        Assert.Equal(("Tampa", "FL", "US", false), (historical.City, historical.Region, historical.CountryCode, historical.IsActive));
        Assert.Equal(CreatedAt.AddMinutes(1), historical.UpdatedAt);

        var literal = await api.PageAsync(Stores + "?search=RF_", adminToken, ct);
        Assert.Equal(north.Id, Assert.Single(literal.Items).Id);
        Assert.Empty((await api.PageAsync(Stores + "?search=%25", adminToken, ct)).Items);
        Assert.Empty((await api.PageAsync(Stores + "?isActive=false", api.Token(viewer.IdentitySubject), ct)).Items);
    });

    [Fact]
    public Task MalformedQueryParametersReturnValidationProblems() => RunAsync(async (_, api, admin, ct) =>
    {
        var token = api.Token(admin.IdentitySubject, mfa: true);
        foreach (var query in new[] { "limit=0", "limit=101", "limit=two", "limit=", "sort=name", "sort=", "code=", "code=%2F", "limit=1&limit=2", "offset=1",
            "search=%20", "isActive=closed", "isActive=true&isActive=false" })
        {
            using var response = await api.GetAsync($"{Stores}?{query}", token, ct);
            await AssertProblemAsync(response, HttpStatusCode.BadRequest, "validation-failed", ct);
        }
    });

    [Fact]
    public Task CursorCannotBeTamperedWithOrReusedForAnotherQueryOrActor() => RunAsync(async (db, api, admin, ct) =>
    {
        var secondAdmin = User("second-admin", isAdmin: true);
        db.AddRange(secondAdmin, MakeStore("NORTH"), MakeStore("SOUTH"));
        await db.SaveChangesAsync(ct);
        var token = api.Token(admin.IdentitySubject, mfa: true);
        var first = await api.PageAsync($"{Stores}?limit=1", token, ct);
        Assert.NotNull(first.NextCursor);

        var midpoint = first.NextCursor.Length / 2;
        var changed = first.NextCursor[..midpoint] + (first.NextCursor[midpoint] == 'A' ? 'B' : 'A') + first.NextCursor[(midpoint + 1)..];
        foreach (var path in new[] { WithCursor($"{Stores}?limit=1", changed), WithCursor($"{Stores}?limit=2", first.NextCursor),
                     WithCursor($"{Stores}?limit=1&sort=-code", first.NextCursor), WithCursor($"{Stores}?limit=1&code=NORTH", first.NextCursor),
                     $"{Stores}?cursor=", $"{Stores}?cursor={new string('A', 2049)}" })
        {
            using var response = await api.GetAsync(path, token, ct);
            await AssertProblemAsync(response, HttpStatusCode.BadRequest, "invalid-cursor", ct);
        }

        var next = WithCursor($"{Stores}?limit=1", first.NextCursor);
        foreach (var otherToken in new[] { api.Token(secondAdmin.IdentitySubject, mfa: true), api.Token(admin.IdentitySubject) })
        {
            using var response = await api.GetAsync(next, otherToken, ct);
            await AssertProblemAsync(response, HttpStatusCode.BadRequest, "invalid-cursor", ct);
        }
    });

    [Fact]
    public Task ListAndDetailEnforceCurrentRoleAndStoreVisibility() => RunAsync(async (db, api, admin, ct) =>
    {
        var a = MakeStore("A-NORTH");
        var b = MakeStore("B-SOUTH");
        var c = MakeStore("C-EAST");
        var d = MakeStore("D-CLOSED");
        d.SetActive(false, CreatedAt);
        var staff = User("staff");
        var viewer = User("viewer");
        var unassigned = User("unassigned");
        var bGrant = Grant(staff, b, StoreRoles.Associate);
        db.AddRange(a, b, c, d, staff, viewer, unassigned, Grant(staff, a, StoreRoles.Associate), bGrant,
            Grant(staff, d, StoreRoles.Manager), Grant(viewer, c, StoreRoles.Viewer));
        await db.SaveChangesAsync(ct);

        var staffToken = api.Token(staff.IdentitySubject);
        var viewerToken = api.Token(viewer.IdentitySubject);
        var adminToken = api.Token(admin.IdentitySubject, mfa: true);
        Assert.Equal(new[] { a.Id, b.Id }, (await api.PageAsync(Stores, staffToken, ct)).Items.Select(store => store.Id));
        Assert.Equal(c.Id, Assert.Single((await api.PageAsync(Stores, viewerToken, ct)).Items).Id);
        Assert.Empty((await api.PageAsync(Stores, api.Token(unassigned.IdentitySubject), ct)).Items);
        Assert.Empty((await api.PageAsync(Stores, api.Token(admin.IdentitySubject), ct)).Items);
        Assert.Equal(new[] { a.Id, b.Id, c.Id, d.Id }, (await api.PageAsync(Stores, adminToken, ct)).Items.Select(store => store.Id));
        var firstPage = await api.PageAsync($"{Stores}?limit=1", staffToken, ct);
        Assert.NotNull(firstPage.NextCursor);

        bGrant.RevokedAt = CreatedAt.AddHours(1);
        await db.SaveChangesAsync(ct);
        var continued = await api.PageAsync(WithCursor($"{Stores}?limit=1", firstPage.NextCursor), staffToken, ct);
        Assert.Empty(continued.Items);
        Assert.Null(continued.NextCursor);

        using var assigned = await api.GetAsync($"{Stores}/{a.Id}", staffToken, ct);
        Assert.Equal(HttpStatusCode.OK, assigned.StatusCode);
        using var historical = await api.GetAsync($"{Stores}/{d.Id}", adminToken, ct);
        Assert.Equal(HttpStatusCode.OK, historical.StatusCode);
        var missingId = Guid.NewGuid();
        foreach (var id in new[] { b.Id, c.Id, d.Id, missingId })
        {
            using var restricted = await api.GetAsync($"{Stores}/{id}", staffToken, ct);
            await AssertProblemAsync(restricted, HttpStatusCode.Forbidden, "forbidden", ct);
        }

        using var missing = await api.GetAsync($"{Stores}/{missingId}", adminToken, ct);
        await AssertProblemAsync(missing, HttpStatusCode.NotFound, "not-found", ct);
    });

    private Task RunAsync(Func<RetailFlowDbContext, StoreApi, UserAccount, CancellationToken, Task> test) =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync(ct);
            var admin = User("admin", isAdmin: true);
            db.UserAccounts.Add(admin);
            await db.SaveChangesAsync(ct);

            using var signingKey = RSA.Create(2048);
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
                        bearer.BackchannelHttpHandler = new OidcTestBackchannel(Issuer, Issuer, KeyId, signingKey.ExportParameters(false)));
                });
            });
            using var client = factory.CreateClient();
            await test(db, new StoreApi(client, new RsaSecurityKey(signingKey) { KeyId = KeyId }), admin, ct);
        });

    private static string WithCursor(string path, string cursor) =>
        path + (path.Contains('?') ? "&" : "?") + "cursor=" + Uri.EscapeDataString(cursor);

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code, CancellationToken ct)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        Assert.Equal(code, problem.RootElement.GetProperty("code").GetString());
    }

    private static UserAccount User(string subject, bool isAdmin = false) => new()
    {
        Id = Guid.NewGuid(),
        IdentityIssuer = Issuer,
        IdentitySubject = subject,
        IsAdmin = isAdmin,
        CreatedAt = CreatedAt
    };

    private static Store MakeStore(string code) => new(Guid.NewGuid(), code, code, "Tampa", "FL", "US", CreatedAt);

    private static StoreMembership Grant(UserAccount user, Store store, string role) => new()
    {
        UserId = user.Id,
        StoreId = store.Id,
        Role = role,
        GrantedAt = CreatedAt
    };

    private sealed record StorePage(StoreDetails[] Items, string? NextCursor);

    private sealed class StoreApi(HttpClient client, RsaSecurityKey key)
    {
        public string Token(string subject, bool mfa = false) => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            Claims = new Dictionary<string, object> { ["sub"] = subject, ["roles"] = "admin", ["acr"] = mfa ? AdminAcr : "0" },
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256)
        });

        public async Task<HttpResponseMessage> GetAsync(string path, string token, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await client.SendAsync(request, ct);
        }

        public async Task<StorePage> PageAsync(string path, string token, CancellationToken ct)
        {
            using var response = await GetAsync(path, token, ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            return Assert.IsType<StorePage>(await response.Content.ReadFromJsonAsync<StorePage>(cancellationToken: ct));
        }
    }
}
