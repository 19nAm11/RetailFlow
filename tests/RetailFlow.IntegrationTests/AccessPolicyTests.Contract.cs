using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Application.Access;
using RetailFlow.Domain.Catalog;
using RetailFlow.Infrastructure.Persistence.Entities;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    private const string StoreCollection = "/api/v1/stores";
    private const string ProductCollection = "/api/v1/products";
    private const string UserCollection = "/api/v1/admin/users";
    private const string ProfileRoute = "/api/v1/users/me";
    private const string SummaryRoute = "/api/v1/analytics/orders/summary";

    [Fact]
    public Task LiveEndpointsEnforceTheRoleMatrix() => RunAsync(async (db, api, ct) =>
    {
        var resources = await SeedStoreResourcesAsync(db, ct);
        var admin = User("admin", isAdmin: true);
        var manager = User("manager");
        var viewer = User("viewer");
        var unassigned = User("unassigned");
        var disabled = User("disabled", isAdmin: true, disabled: true);
        db.AddRange(admin, manager, viewer, unassigned, disabled,
            Membership(manager, resources.North, StoreRoles.Manager), Membership(viewer, resources.North, StoreRoles.Viewer));
        await db.SaveChangesAsync(ct);

        var north = $"{StoreCollection}/{resources.North.Id}";
        var product = $"{ProductCollection}/{resources.Product.Id}";
        var member = $"{UserCollection}/{viewer.Id}/store-memberships/{resources.North.Id}";
        var endpoints = new (HttpMethod Method, string Path, AccessLevel Level, HttpStatusCode Success, object? Body)[]
        {
            (HttpMethod.Get, ProfileRoute, AccessLevel.Account, HttpStatusCode.OK, null),
            (HttpMethod.Get, StoreCollection, AccessLevel.Account, HttpStatusCode.OK, null),
            (HttpMethod.Get, north, AccessLevel.Store, HttpStatusCode.OK, null),
            (HttpMethod.Get, $"{north}/products", AccessLevel.Store, HttpStatusCode.OK, null),
            (HttpMethod.Get, $"{north}/products/{resources.Product.Id}", AccessLevel.Store, HttpStatusCode.OK, null),
            (HttpMethod.Get, $"{north}/inventory", AccessLevel.Store, HttpStatusCode.OK, null),
            (HttpMethod.Get, $"{north}/inventory/{resources.Product.Id}", AccessLevel.Store, HttpStatusCode.OK, null),
            (HttpMethod.Get, InventoryDetailPath(resources.North.Id, resources.Product.Id), AccessLevel.Store, HttpStatusCode.OK, null),
            (HttpMethod.Get, $"{north}/orders/{resources.NorthOrder.Id}", AccessLevel.Store, HttpStatusCode.OK, null),
            (HttpMethod.Post, SummaryRoute, AccessLevel.Store, HttpStatusCode.OK,
                new { storeIds = new[] { resources.North.Id }, from = CreatedAt, to = CreatedAt.AddDays(1) }),
            (HttpMethod.Get, ProductCollection, AccessLevel.Admin, HttpStatusCode.OK, null),
            (HttpMethod.Get, product, AccessLevel.Admin, HttpStatusCode.OK, null),
            (HttpMethod.Get, UserCollection, AccessLevel.Admin, HttpStatusCode.OK, null),
            (HttpMethod.Get, $"{UserCollection}/{viewer.Id}", AccessLevel.Admin, HttpStatusCode.OK, null),
            (HttpMethod.Get, member, AccessLevel.Admin, HttpStatusCode.OK, null),
            (HttpMethod.Post, StoreCollection, AccessLevel.Admin, HttpStatusCode.Created,
                new { code = "MATRIX", name = "Matrix Store", city = "Tampa", countryCode = "US" }),
            (HttpMethod.Patch, north, AccessLevel.Admin, HttpStatusCode.OK, new { name = "Renamed" }),
            (HttpMethod.Post, ProductCollection, AccessLevel.Admin, HttpStatusCode.Created,
                new { sku = "MATRIX", name = "Matrix Product", unitPrice = 2.00m }),
            (HttpMethod.Patch, product, AccessLevel.Admin, HttpStatusCode.OK, new { description = "Updated" }),
            (HttpMethod.Post, UserCollection, AccessLevel.Admin, HttpStatusCode.Created,
                new { identityIssuer = Issuer, identitySubject = "new-account" }),
            (HttpMethod.Put, member, AccessLevel.Admin, HttpStatusCode.OK, new { role = StoreRoles.Viewer }),
            (HttpMethod.Delete, member, AccessLevel.Admin, HttpStatusCode.NoContent, null)
        };

        var actors = new (string Label, string? Token, AccessLevel Level)[]
        {
            ("anonymous", null, AccessLevel.Denied),
            ("unknown subject", api.Token("unknown", mfa: true), AccessLevel.Denied),
            ("disabled admin", api.Token(disabled.IdentitySubject, mfa: true), AccessLevel.Denied),
            ("admin without MFA", api.Token(admin.IdentitySubject), AccessLevel.Account),
            ("unassigned", api.Token(unassigned.IdentitySubject, mfa: true), AccessLevel.Account),
            ("manager", api.Token(manager.IdentitySubject, mfa: true), AccessLevel.Store),
            ("associate", api.Token(resources.Staff.IdentitySubject, mfa: true), AccessLevel.Store),
            ("viewer", api.Token(viewer.IdentitySubject, mfa: true), AccessLevel.Store),
            ("admin with MFA", api.Token(admin.IdentitySubject, mfa: true), AccessLevel.Admin)
        };

        foreach (var endpoint in endpoints)
        {
            foreach (var actor in actors)
            {
                using var response = await api.SendAsync(endpoint.Method, endpoint.Path, actor.Token, ct, endpoint.Body);
                var expected = actor.Token is null ? HttpStatusCode.Unauthorized
                    : actor.Level >= endpoint.Level ? endpoint.Success : HttpStatusCode.Forbidden;
                Assert.True(response.StatusCode == expected,
                    $"{actor.Label}, {endpoint.Method} {endpoint.Path}: expected {expected}, got {response.StatusCode}.");
                Assert.True(response.Headers.CacheControl?.NoStore, $"Missing no-store for {endpoint.Method} {endpoint.Path}.");
                if (expected is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    await AssertContractProblemAsync(response, expected, ct);
                }
            }
        }
    });

    [Fact]
    public Task ResourceIdsAndAnalyticsValidationFollowTheSameErrorContract() => RunAsync(async (db, api, ct) =>
    {
        var data = await SeedStoreResourcesAsync(db, ct);
        var admin = User("admin", isAdmin: true);
        db.UserAccounts.Add(admin);
        await db.SaveChangesAsync(ct);
        var adminToken = api.Token("admin", mfa: true);
        var staff = api.Token(data.Staff.IdentitySubject);
        var north = $"{StoreCollection}/{data.North.Id}";
        var south = $"{StoreCollection}/{data.South.Id}";
        var missing = Guid.NewGuid();

        foreach (var path in new[] { $"{StoreCollection}/bad", $"{StoreCollection}/{Guid.Empty}", $"{StoreCollection}/{missing}",
                     $"{ProductCollection}/bad", $"{ProductCollection}/{Guid.Empty}", $"{ProductCollection}/{missing}",
                     $"{UserCollection}/bad", $"{UserCollection}/{Guid.Empty}", $"{UserCollection}/{missing}",
                     $"{UserCollection}/{admin.Id}/store-memberships/bad", $"{UserCollection}/{admin.Id}/store-memberships/{missing}" })
        {
            using var response = await api.SendAsync(HttpMethod.Get, path, adminToken, ct);
            await AssertContractProblemAsync(response, HttpStatusCode.NotFound, ct);
        }

        foreach (var path in new[] { $"{north}/orders/{data.SouthOrder.Id}", $"{north}/orders/{missing}",
                     $"{north}/inventory/{missing}", $"{north}/products/{missing}" })
        {
            using var response = await api.SendAsync(HttpMethod.Get, path, staff, ct);
            await AssertContractProblemAsync(response, HttpStatusCode.NotFound, ct);
        }

        foreach (var path in new[] { south, $"{south}/products", $"{south}/products/{data.Product.Id}", $"{south}/inventory/{data.Product.Id}",
                     $"{south}/orders/{data.SouthOrder.Id}", $"{StoreCollection}/{missing}" })
        {
            using var response = await api.SendAsync(HttpMethod.Get, path, staff, ct);
            await AssertContractProblemAsync(response, HttpStatusCode.Forbidden, ct);
        }

        foreach (var (ids, from, to) in new[]
                 {
                     (new[] { data.North.Id, data.North.Id }, "2026-01-01T00:00:00Z", "2026-01-02T00:00:00Z"),
                     (new[] { Guid.Empty }, "2026-01-01T00:00:00Z", "2026-01-02T00:00:00Z"),
                     (Array.Empty<Guid>(), "2026-01-01T00:00:00Z", "2026-01-02T00:00:00Z"),
                     (new[] { data.North.Id }, "2026-01-01T00:00:00", "2026-01-02T00:00:00Z"),
                     (new[] { data.North.Id }, "2026-01-01T01:00:00+01:00", "2026-01-02T00:00:00Z"),
                     (new[] { data.North.Id }, "2026-01-02T00:00:00Z", "2026-01-01T00:00:00Z")
                 })
        {
            using var response = await api.SendAsync(HttpMethod.Post, SummaryRoute, staff, ct, new { storeIds = ids, from, to });
            await AssertContractProblemAsync(response, HttpStatusCode.BadRequest, ct);
        }
    });

    [Fact]
    public Task MembershipChangesAreAuditedOnceAndApplyToAnExistingToken() => RunAsync(async (db, api, ct) =>
    {
        var store = MakeStore("MEMBERS");
        var admin = User("admin", isAdmin: true);
        var member = User("member");
        db.AddRange(store, admin, member);
        await db.SaveChangesAsync(ct);
        var link = $"{UserCollection}/{member.Id}/store-memberships/{store.Id}";
        var token = api.Token("admin", mfa: true);
        var memberToken = api.Token("member");
        var scoped = $"{StoreCollection}/{store.Id}/products";

        await ExpectAsync(HttpMethod.Get, link, HttpStatusCode.NotFound);
        await ExpectAsync(HttpMethod.Delete, link, HttpStatusCode.NoContent);
        await ExpectAsync(HttpMethod.Put, link, HttpStatusCode.BadRequest, new { role = "admin" });
        await ExpectAsync(HttpMethod.Put, link, HttpStatusCode.BadRequest, new { role = "viewer", userId = admin.Id });
        await ExpectAsync(HttpMethod.Put, $"{UserCollection}/{member.Id}/store-memberships/{Guid.NewGuid()}", HttpStatusCode.NotFound, new { role = "viewer" });
        await ExpectAsync(HttpMethod.Delete, $"{UserCollection}/{Guid.NewGuid()}/store-memberships/{store.Id}", HttpStatusCode.NotFound);
        using var denied = await api.SendAsync(HttpMethod.Get, scoped, memberToken, ct);
        await AssertContractProblemAsync(denied, HttpStatusCode.Forbidden, ct);

        var body = new { role = "viewer" };
        var results = await Task.WhenAll(api.SendAsync(HttpMethod.Put, link, token, ct, body), api.SendAsync(HttpMethod.Put, link, token, ct, body));
        using var first = results[0];
        using var second = results[1];
        var created = Assert.Single(results, response => response.StatusCode == HttpStatusCode.Created);
        Assert.Single(results, response => response.StatusCode == HttpStatusCode.OK);
        Assert.NotNull(created.Headers.Location);
        await ExpectAsync(HttpMethod.Get, created.Headers.Location.ToString(), HttpStatusCode.OK);
        using var allowed = await api.SendAsync(HttpMethod.Get, scoped, memberToken, ct);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);

        await ExpectAsync(HttpMethod.Put, link, HttpStatusCode.OK, new { role = "manager" });
        using var profile = await api.SendAsync(HttpMethod.Get, ProfileRoute, memberToken, ct);
        using var json = JsonDocument.Parse(await profile.Content.ReadAsStringAsync(ct));
        var grant = Assert.Single(json.RootElement.GetProperty("memberships").EnumerateArray());
        Assert.Equal("manager", grant.GetProperty("role").GetString());
        await ExpectAsync(HttpMethod.Delete, link, HttpStatusCode.NoContent);
        await ExpectAsync(HttpMethod.Delete, link, HttpStatusCode.NoContent);
        await ExpectAsync(HttpMethod.Get, link, HttpStatusCode.NotFound);
        using var revoked = await api.SendAsync(HttpMethod.Get, scoped, memberToken, ct);
        await AssertContractProblemAsync(revoked, HttpStatusCode.Forbidden, ct);
        await ExpectAsync(HttpMethod.Put, link, HttpStatusCode.OK, body);

        var persisted = await db.StoreMemberships.AsNoTracking().SingleAsync(ct);
        Assert.Equal((member.Id, store.Id, "viewer"), (persisted.UserId, persisted.StoreId, persisted.Role));
        Assert.Null(persisted.RevokedAt);
        var audit = await db.AccessAudit.AsNoTracking().OrderBy(entry => entry.OccurredAt).ToListAsync(ct);
        Assert.Equal(new[] { "membership.grant", "membership.update", "membership.revoke", "membership.reactivate" }, audit.Select(entry => entry.Action));
        Assert.All(audit, entry => Assert.Equal((admin.Id, member.Id, store.Id), (entry.ActorUserId, entry.TargetUserId, entry.StoreId)));

        async Task ExpectAsync(HttpMethod method, string path, HttpStatusCode status, object? request = null)
        {
            using var response = await api.SendAsync(method, path, token, ct, request);
            Assert.Equal(status, response.StatusCode);
        }
    });

    [Fact]
    public Task AdminAndStoreCatalogPaginationBindCursorsToActorStoreAndOptions() => RunAsync(async (db, api, ct) =>
    {
        var admin = User("admin", isAdmin: true);
        var otherAdmin = User("other-admin", isAdmin: true);
        var viewer = User("viewer");
        var firstStore = MakeStore("FIRST");
        var secondStore = MakeStore("SECOND");
        db.AddRange(admin, otherAdmin, viewer, firstStore, secondStore, Membership(viewer, firstStore, "viewer"), Membership(viewer, secondStore, "viewer"));
        db.UserAccounts.AddRange(Enumerable.Range(0, 103).Select(index => User($"disabled-{index}", disabled: true)));
        var inactive = new Product(Guid.NewGuid(), "CAT-02", "Alpha", null, 9999999999.99m, CreatedAt);
        inactive.SetActive(false, CreatedAt.AddMinutes(1));
        db.Products.AddRange(new Product(Guid.NewGuid(), "CAT-01", "Zeta", null, 3m, CreatedAt), inactive);
        await db.SaveChangesAsync(ct);

        var adminToken = api.Token("admin", mfa: true);
        const string userPath = UserCollection + "?enabled=false&limit=100";
        var users = await PageAsync(userPath, adminToken);
        Assert.Equal(100, users.Items.Length);
        Assert.All(users.Items, user => Assert.Equal(new[] { "createdAt", "disabledAt", "id", "isAdmin" },
            user.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal)));
        var lastUsers = await PageAsync(Next(userPath, users.Cursor), adminToken);
        Assert.Equal(3, lastUsers.Items.Length);
        Assert.Null(lastUsers.Cursor);
        var ids = users.Items.Concat(lastUsers.Items).Select(user => user.GetProperty("id").GetGuid()).ToArray();
        Assert.Equal(103, ids.Distinct().Count());
        Assert.Equal(ids.OrderDescending(), ids);

        await BadQueryAsync($"{UserCollection}?limit=101", adminToken, "validation-failed");
        await BadQueryAsync($"{UserCollection}?sort=issuer", adminToken, "validation-failed");
        await BadQueryAsync($"{UserCollection}?enabled=null", adminToken, "validation-failed");
        await BadQueryAsync(Next(userPath, users.Cursor), api.Token("other-admin", mfa: true), "invalid-cursor");
        await BadQueryAsync(Next($"{UserCollection}?enabled=true&limit=100", users.Cursor), adminToken, "invalid-cursor");

        var token = api.Token("viewer");
        var catalog = $"{StoreCollection}/{firstStore.Id}/products";
        var catalogPath = $"{catalog}?limit=1&sort=-sku";
        var products = await PageAsync(catalogPath, token);
        var product = Assert.Single(products.Items);
        Assert.Equal("CAT-02", product.GetProperty("sku").GetString());
        Assert.Equal(new[] { "currency", "id", "isActive", "name", "sku", "unitPrice" },
            product.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal));
        Assert.Equal(9999999999.99m, product.GetProperty("unitPrice").GetDecimal());
        Assert.Equal("USD", product.GetProperty("currency").GetString());
        Assert.False(product.GetProperty("isActive").GetBoolean());
        var last = await PageAsync(Next(catalogPath, products.Cursor), token);
        Assert.Equal("CAT-01", Assert.Single(last.Items).GetProperty("sku").GetString());
        Assert.Null(last.Cursor);
        Assert.Single((await PageAsync($"{catalog}?sku=%20cat-01%20", token)).Items);
        Assert.Empty((await PageAsync($"{catalog}?sku=cat", token)).Items);
        await BadQueryAsync(Next($"{StoreCollection}/{secondStore.Id}/products?limit=1&sort=-sku", products.Cursor), token, "invalid-cursor");
        Assert.Equal("CAT-02", Assert.Single((await PageAsync($"{catalog}?search=ALP&isActive=false", token)).Items)
            .GetProperty("sku").GetString());
        Assert.Empty((await PageAsync($"{catalog}?search=ALP&isActive=true", token)).Items);
        var sortedPath = $"{catalog}?search=cat&sort=name&limit=1";
        var sorted = await PageAsync(sortedPath, token);
        Assert.Equal("CAT-02", Assert.Single(sorted.Items).GetProperty("sku").GetString());
        Assert.Equal("CAT-01", Assert.Single((await PageAsync(Next(sortedPath, sorted.Cursor), token)).Items)
            .GetProperty("sku").GetString());
        await BadQueryAsync(Next($"{catalog}?search=cat&sort=-name&limit=1", sorted.Cursor), token, "invalid-cursor");
        await BadQueryAsync($"{catalog}?sort=unitPrice", token, "validation-failed");

        async Task<(JsonElement[] Items, string? Cursor)> PageAsync(string path, string auth)
        {
            using var response = await api.SendAsync(HttpMethod.Get, path, auth, ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return (body.RootElement.GetProperty("items").EnumerateArray().Select(item => item.Clone()).ToArray(),
                body.RootElement.GetProperty("nextCursor").GetString());
        }

        async Task BadQueryAsync(string path, string auth, string code)
        {
            using var response = await api.SendAsync(HttpMethod.Get, path, auth, ct);
            await AssertContractProblemAsync(response, HttpStatusCode.BadRequest, ct, code);
        }
    });

    private static string Next(string path, string? cursor)
    {
        Assert.NotNull(cursor);
        return $"{path}&cursor={Uri.EscapeDataString(cursor)}";
    }

    private static async Task AssertContractProblemAsync(HttpResponseMessage response, HttpStatusCode status, CancellationToken ct, string? code = null)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        Assert.Equal((int)status, body.RootElement.GetProperty("status").GetInt32());
        var expectedCode = code ?? status switch
        {
            HttpStatusCode.Unauthorized => "authentication-required",
            HttpStatusCode.Forbidden => "forbidden",
            HttpStatusCode.NotFound => "not-found",
            _ => "validation-failed"
        };
        Assert.Equal(expectedCode, body.RootElement.GetProperty("code").GetString());
        Assert.Equal($"/api/v1/problems/{expectedCode}", body.RootElement.GetProperty("type").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.RootElement.GetProperty("title").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(body.RootElement.GetProperty("detail").GetString()));
        var correlationId = Assert.Single(response.Headers.GetValues("X-Correlation-ID"));
        Assert.True(Guid.TryParseExact(correlationId, "D", out var id) && id != Guid.Empty);
        Assert.Equal(correlationId, body.RootElement.GetProperty("correlationId").GetString());
        Assert.Equal($"urn:uuid:{correlationId}", body.RootElement.GetProperty("instance").GetString());
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    private enum AccessLevel { Denied, Account, Store, Admin }
}
