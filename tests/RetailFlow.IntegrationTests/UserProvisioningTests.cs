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
public sealed class UserProvisioningTests(PostgreSqlTestDatabase database)
{
    private const string Issuer = "https://identity.invalid/retailflow/";
    private const string OtherIssuer = "https://other-identity.invalid/";
    private const string Audience = "retailflow-user-test";
    private const string KeyId = "fixture-key";
    private const string AdminAcr = "urn:retailflow:acr:mfa";
    private const string MfaTimestampClaim = "https://retailflow.invalid/claims/mfa_at";
    private const string Me = "/api/v1/users/me";
    private const string AdminUsers = "/api/v1/admin/users";
    private static readonly DateTime CreatedAt = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public Task UnknownAndDisabledIdentitiesReceiveTheSameDenialWithoutProvisioning() => RunAsync(async (db, api, ct) =>
    {
        var disabled = User("disallowed", admin: true, disabled: true);
        db.AddRange(disabled, User("Unknown"), User("unknown", issuer: OtherIssuer));
        await db.SaveChangesAsync(ct);

        using var missingToken = await api.GetAsync(Me, subject: null, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, missingToken.StatusCode);
        using var unknown = await api.GetAsync(Me, "unknown", ct);
        using var inactive = await api.GetAsync(Me, disabled.IdentitySubject, ct);
        var unknownDetail = await AssertProblemAsync(unknown, HttpStatusCode.Forbidden, "forbidden", ct);
        Assert.Equal(unknownDetail, await AssertProblemAsync(inactive, HttpStatusCode.Forbidden, "forbidden", ct));

        Assert.Equal(3, await db.UserAccounts.CountAsync(ct));
        Assert.Empty(await db.AccessAudit.ToListAsync(ct));
    });

    [Fact]
    public Task ProfileShowsOnlySafeFieldsAndCurrentEffectiveStoreGrants() => RunAsync(async (db, api, ct) =>
    {
        var staff = User("exact-Staff");
        var store = MakeStore("NORTH");
        var revokedStore = MakeStore("SOUTH");
        var closed = MakeStore("CLOSED");
        closed.SetActive(false, CreatedAt);
        var grant = Grant(staff, store, StoreRoles.Manager);
        var revoked = Grant(staff, revokedStore, StoreRoles.Viewer);
        revoked.RevokedAt = CreatedAt;
        db.AddRange(staff, User("exact-staff"), store, revokedStore, closed, grant, revoked, Grant(staff, closed, StoreRoles.Associate));
        await db.SaveChangesAsync(ct);

        using var response = await api.GetAsync(Me, staff.IdentitySubject, ct, mfa: true);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var profile = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var root = profile.RootElement;
        Assert.Equal(new[] { "createdAt", "globalStorePermissions", "id", "isAdmin", "memberships" },
            root.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal));
        Assert.Equal(staff.Id, root.GetProperty("id").GetGuid());
        Assert.False(root.GetProperty("isAdmin").GetBoolean());
        Assert.Empty(root.GetProperty("globalStorePermissions").EnumerateArray());
        var membership = Assert.Single(root.GetProperty("memberships").EnumerateArray());
        Assert.Equal(store.Id, membership.GetProperty("storeId").GetGuid());
        Assert.Equal("manager", membership.GetProperty("role").GetString());
        Assert.Equal(new[] { "storeRead", "orderWrite", "inventoryWrite", "inventoryAuditRead" },
            membership.GetProperty("permissions").EnumerateArray().Select(permission => permission.GetString()));
        Assert.DoesNotContain(staff.IdentitySubject, root.GetRawText(), StringComparison.Ordinal);

        grant.RevokedAt = CreatedAt;
        await db.SaveChangesAsync(ct);
        using var refreshed = await api.GetAsync(Me, staff.IdentitySubject, ct);
        using var refreshedProfile = JsonDocument.Parse(await refreshed.Content.ReadAsStringAsync(ct));
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        Assert.Empty(refreshedProfile.RootElement.GetProperty("memberships").EnumerateArray());
    });

    [Fact]
    public Task ConcurrentProvisioningCreatesOneAccountAndAuditsWinningGrants() => RunAsync(async (db, api, ct) =>
    {
        const string newSubject = "New-User";
        var actor = User("local-admin", admin: true);
        var store = MakeStore("NORTH");
        db.AddRange(actor, User(newSubject, issuer: OtherIssuer), store);
        await db.SaveChangesAsync(ct);

        var body = new { identityIssuer = Issuer, identitySubject = newSubject, memberships = new[] { new { storeId = store.Id, role = "viewer" } } };
        var responses = await Task.WhenAll(api.PostAsync(actor.IdentitySubject, body, ct, mfa: true),
            api.PostAsync(actor.IdentitySubject, body, ct, mfa: true));
        using var first = responses[0];
        using var second = responses[1];
        var created = Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Created);
        var duplicate = Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Conflict);
        await AssertProblemAsync(duplicate, HttpStatusCode.Conflict, "identity-already-provisioned", ct);

        var account = await db.UserAccounts.AsNoTracking().SingleAsync(user => user.IdentityIssuer == Issuer && user.IdentitySubject == newSubject, ct);
        Assert.False(account.IsAdmin);
        var membership = await db.StoreMemberships.AsNoTracking().SingleAsync(ct);
        Assert.Equal(account.Id, membership.UserId);
        Assert.Equal(StoreRoles.Viewer, membership.Role);
        var audit = await db.AccessAudit.AsNoTracking().OrderBy(entry => entry.Action).ToListAsync(ct);
        Assert.Equal(new[] { "membership.grant", "user.provision" }, audit.Select(entry => entry.Action));
        Assert.All(audit, entry => Assert.Equal((actor.Id, account.Id), (entry.ActorUserId, entry.TargetUserId)));

        Assert.NotNull(created.Headers.Location);
        using var adminView = await api.GetAsync(created.Headers.Location.ToString(), actor.IdentitySubject, ct, mfa: true);
        Assert.Equal(HttpStatusCode.OK, adminView.StatusCode);
        using var accountView = await api.GetAsync(Me, newSubject, ct);
        Assert.Equal(HttpStatusCode.OK, accountView.StatusCode);
        using var profile = JsonDocument.Parse(await accountView.Content.ReadAsStringAsync(ct));
        Assert.Equal(account.Id, profile.RootElement.GetProperty("id").GetGuid());
    });

    [Fact]
    public Task OnlyAnEnabledLocalAdminWithMfaCanProvisionAndUntrustedIssuersAreRejected() => RunAsync(async (db, api, ct) =>
    {
        var admin = User("admin", admin: true);
        var disabled = User("disabled-admin", admin: true, disabled: true);
        var staff = User("staff");
        db.AddRange(admin, disabled, staff);
        await db.SaveChangesAsync(ct);
        var body = new { identityIssuer = Issuer, identitySubject = "new-user" };

        using var withoutMfa = await api.PostAsync(admin.IdentitySubject, body, ct);
        using var unprivileged = await api.PostAsync(staff.IdentitySubject, body, ct, mfa: true);
        using var inactive = await api.PostAsync(disabled.IdentitySubject, body, ct, mfa: true);
        Assert.All(new[] { withoutMfa, unprivileged, inactive }, denied => Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode));

        using var wrongIssuer = await api.PostAsync(admin.IdentitySubject, new { identityIssuer = OtherIssuer, body.identitySubject }, ct, mfa: true);
        Assert.Equal(HttpStatusCode.BadRequest, wrongIssuer.StatusCode);
        using var absentStore = await api.PostAsync(admin.IdentitySubject,
            new { body.identityIssuer, body.identitySubject, memberships = new[] { new { storeId = Guid.NewGuid(), role = "viewer" } } },
            ct, mfa: true);
        Assert.Equal(HttpStatusCode.NotFound, absentStore.StatusCode);
        Assert.Equal(3, await db.UserAccounts.CountAsync(ct));
        Assert.Empty(await db.AccessAudit.ToListAsync(ct));
    });

    [Fact]
    public Task ProfileRequiresFreshConfiguredMfaForGlobalAdminPermissions() => RunAsync(async (db, api, ct) =>
    {
        var admin = User("admin", admin: true);
        db.UserAccounts.Add(admin);
        await db.SaveChangesAsync(ct);

        using var stale = await api.GetAsync(Me, admin.IdentitySubject, ct, mfaTimestamp: DateTimeOffset.UtcNow.AddMinutes(-6).ToUnixTimeSeconds());
        using var fresh = await api.GetAsync(Me, admin.IdentitySubject, ct, mfaTimestamp: DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Assert.Equal(HttpStatusCode.OK, stale.StatusCode);
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
        using var staleProfile = JsonDocument.Parse(await stale.Content.ReadAsStringAsync(ct));
        using var freshProfile = JsonDocument.Parse(await fresh.Content.ReadAsStringAsync(ct));
        Assert.False(staleProfile.RootElement.GetProperty("isAdmin").GetBoolean());
        Assert.Empty(staleProfile.RootElement.GetProperty("globalStorePermissions").EnumerateArray());
        Assert.True(freshProfile.RootElement.GetProperty("isAdmin").GetBoolean());
        Assert.Equal(new[] { "storeRead", "inventoryAuditRead" }, freshProfile.RootElement.GetProperty("globalStorePermissions")
            .EnumerateArray().Select(permission => permission.GetString()));
    }, useMfaTimestamp: true);

    private Task RunAsync(Func<RetailFlowDbContext, UserApi, CancellationToken, Task> test, bool useMfaTimestamp = false) =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync(ct);
            using var signingKey = RSA.Create(2048);
            using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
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
                        ["Authentication:AdminMfaAcr"] = useMfaTimestamp ? null : AdminAcr,
                        ["Authentication:AdminMfaTimestampClaim"] = useMfaTimestamp ? MfaTimestampClaim : null
                    });
                });
                builder.ConfigureTestServices(services =>
                    services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, bearer =>
                        bearer.BackchannelHttpHandler = new OidcTestBackchannel(Issuer, Issuer, KeyId, signingKey.ExportParameters(false))));
            });
            using var client = factory.CreateClient();
            await test(db, new UserApi(client, new RsaSecurityKey(signingKey) { KeyId = KeyId }), ct);
        });

    private static async Task<string?> AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code, CancellationToken ct)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        Assert.Equal(code, problem.RootElement.GetProperty("code").GetString());
        return problem.RootElement.GetProperty("detail").GetString();
    }

    private static UserAccount User(string subject, bool admin = false, bool disabled = false, string issuer = Issuer) => new()
    {
        Id = Guid.NewGuid(),
        IdentityIssuer = issuer,
        IdentitySubject = subject,
        CreatedAt = CreatedAt,
        IsAdmin = admin,
        DisabledAt = disabled ? CreatedAt : null
    };

    private static Store MakeStore(string code) => new(Guid.NewGuid(), code, code, "Tampa", "FL", "US", CreatedAt);

    private static StoreMembership Grant(UserAccount user, Store store, string role) => new()
    {
        UserId = user.Id,
        StoreId = store.Id,
        Role = role,
        GrantedAt = CreatedAt
    };

    private sealed class UserApi(HttpClient client, RsaSecurityKey key)
    {
        public Task<HttpResponseMessage> GetAsync(string path, string? subject, CancellationToken ct, bool mfa = false,
            long? mfaTimestamp = null) => SendAsync(HttpMethod.Get, path, subject, null, mfa, mfaTimestamp, ct);

        public Task<HttpResponseMessage> PostAsync(string subject, object body, CancellationToken ct, bool mfa = false) =>
            SendAsync(HttpMethod.Post, AdminUsers, subject, body, mfa, null, ct);

        private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? subject, object? body,
            bool mfa, long? mfaTimestamp, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(method, path);
            if (subject is not null)
            {
                var claims = new Dictionary<string, object> { ["sub"] = subject, ["roles"] = "admin", ["email"] = "test@identity.invalid" };
                if (mfa)
                {
                    claims["acr"] = AdminAcr;
                }

                if (mfaTimestamp.HasValue)
                {
                    claims[MfaTimestampClaim] = mfaTimestamp.Value;
                }

                var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
                {
                    Issuer = Issuer,
                    Audience = Audience,
                    Claims = claims,
                    SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256)
                });
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            if (body is not null)
            {
                request.Content = JsonContent.Create(body);
            }

            return await client.SendAsync(request, ct);
        }
    }
}
