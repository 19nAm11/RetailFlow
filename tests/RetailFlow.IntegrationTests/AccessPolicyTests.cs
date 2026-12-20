using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using RetailFlow.Application.Access;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Infrastructure.Persistence.Entities;
using Xunit;
using Xunit.Abstractions;

namespace RetailFlow.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
[Trait("Category", "PostgreSql")]
public sealed partial class AccessPolicyTests(PostgreSqlTestDatabase database, ITestOutputHelper output)
{
    private const string Issuer = "https://identity.invalid/access-tests/";
    private const string Audience = "retailflow-access-tests";
    private const string KeyId = "test-identity-key";
    private const string AdminAcr = "urn:retailflow:acr:mfa";
    private const string Prefix = "/access-policy-test/";
    private static readonly DateTime CreatedAt = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public Task AnonymousOrderAndInventoryWritesLeavePostgresUnchanged() => RunAsync(async (db, api, ct) =>
    {
        var store = MakeStore("SECURITY");
        var product = new Product(Guid.NewGuid(), "SEC-01", "Security fixture", null, 1.25m, CreatedAt);
        db.AddRange(store, product, new InventoryBalance(store.Id, product.Id, CreatedAt, onHand: 10));
        await db.SaveChangesAsync(ct);
        var cart = new { storeId = store.Id, items = new[] { new { productId = product.Id, quantity = 1 } } };
        var receipt = new { storeId = store.Id, productId = product.Id, kind = "receipt", reason = "Delivery", quantityDelta = 5 };
        using var order = await api.SendAsync(HttpMethod.Post, "/api/v1/orders", null, ct, cart, "anonymous-order");
        using var adjustment = await api.SendAsync(HttpMethod.Post, "/api/v1/inventory/adjustments", null, ct, receipt);
        Assert.Equal(HttpStatusCode.Unauthorized, order.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, adjustment.StatusCode);
        var counts = await ReadAcceptanceCountsAsync(db, ct);
        Assert.Equal(new AcceptanceCounts(10, 0, 10, 0, 0, 0, 0, 0, 0, 0, 0, 0), counts);
    });

    [Fact]
    public Task EveryRoleMatchesThePermissionMatrix() => RunAsync(async (db, api, ct) =>
    {
        var store = MakeStore("NORTH");
        var admin = User("admin", isAdmin: true);
        var manager = User("manager");
        var associate = User("associate");
        var viewer = User("viewer");
        db.AddRange(store, admin, manager, associate, viewer, Membership(manager, store, StoreRoles.Manager),
            Membership(associate, store, StoreRoles.Associate), Membership(viewer, store, StoreRoles.Viewer));
        await db.SaveChangesAsync(ct);

        var tokens = new[]
        {
            api.Token(admin.IdentitySubject, mfa: true), api.Token(manager.IdentitySubject),
            api.Token(associate.IdentitySubject), api.Token(viewer.IdentitySubject)
        };
        var matrix = new (string Operation, bool StoreScoped, bool[] Allowed)[]
        {
            ("account", false, [true, true, true, true]),
            ("manage-stores", false, [true, false, false, false]),
            ("manage-products", false, [true, false, false, false]),
            ("store-read", true, [true, true, true, true]),
            ("adjust-inventory", true, [false, true, false, false]),
            ("create-order", true, [false, true, true, false]),
            ("confirm-order", true, [false, true, true, false]),
            ("cancel-order", true, [false, true, true, false]),
            ("reports", true, [true, true, true, true]),
            ("inventory-audit", true, [true, true, false, false])
        };

        foreach (var (operation, storeScoped, allowed) in matrix)
        {
            var path = storeScoped ? $"{operation}/{store.Id}" : operation;
            for (var role = 0; role < tokens.Length; role++)
            {
                var expected = allowed[role] ? HttpStatusCode.NoContent : HttpStatusCode.Forbidden;
                await api.AssertStatusAsync(path, tokens[role], expected, ct);
            }
        }
    });

    [Fact]
    public Task RequestsMustUseAnAuthorizedRouteStoreAndRevocationTakesEffectOnTheSameToken() => RunAsync(async (db, api, ct) =>
    {
        var store = MakeStore("NORTH");
        var other = MakeStore("SOUTH");
        var manager = User("manager");
        var membership = Membership(manager, store, StoreRoles.Manager);
        db.AddRange(store, other, manager, membership);
        await db.SaveChangesAsync(ct);
        var token = api.Token(manager.IdentitySubject);

        await api.AssertStatusAsync($"create-order/{store.Id}?storeId={other.Id}", token, HttpStatusCode.NoContent, ct);
        await api.AssertStatusAsync($"create-order/{other.Id}?storeId={store.Id}", token, HttpStatusCode.Forbidden, ct);
        await api.AssertStatusAsync($"reports/{other.Id}", token, HttpStatusCode.Forbidden, ct);
        await api.AssertStatusAsync($"adjust-inventory?storeId={store.Id}", token, HttpStatusCode.Forbidden, ct);
        await api.AssertStatusAsync("store-read/not-a-guid", token, HttpStatusCode.Forbidden, ct);
        await api.AssertStatusAsync($"store-read/{Guid.Empty}", token, HttpStatusCode.Forbidden, ct);

        membership.RevokedAt = CreatedAt.AddMinutes(1);
        await db.SaveChangesAsync(ct);
        await api.AssertStatusAsync($"create-order/{store.Id}", token, HttpStatusCode.Forbidden, ct);
        await api.AssertStatusAsync($"store-read/{store.Id}", token, HttpStatusCode.Forbidden, ct);
    });

    [Fact]
    public Task AdminMfaControlsGlobalAccessWhileStaffWritesRequireAnActiveAssignment() => RunAsync(async (db, api, ct) =>
    {
        var active = MakeStore("NORTH");
        var unassigned = MakeStore("SOUTH");
        var closed = MakeStore("CLOSED");
        closed.SetActive(false, CreatedAt);
        var admin = User("admin", isAdmin: true);
        var staff = User("staff");
        db.AddRange(active, unassigned, closed, admin, staff, Membership(admin, active, StoreRoles.Manager),
            Membership(admin, closed, StoreRoles.Manager), Membership(staff, closed, StoreRoles.Manager));
        await db.SaveChangesAsync(ct);

        var withoutMfa = api.Token(admin.IdentitySubject);
        var withMfa = api.Token(admin.IdentitySubject, mfa: true);
        await api.AssertStatusAsync("manage-stores", withoutMfa, HttpStatusCode.Forbidden, ct);
        await api.AssertStatusAsync($"reports/{unassigned.Id}", withoutMfa, HttpStatusCode.Forbidden, ct);
        await api.AssertStatusAsync($"confirm-order/{active.Id}", withoutMfa, HttpStatusCode.NoContent, ct);
        await api.AssertStatusAsync($"reports/{unassigned.Id}", withMfa, HttpStatusCode.NoContent, ct);
        await api.AssertStatusAsync($"reports/{closed.Id}", withMfa, HttpStatusCode.NoContent, ct);
        await api.AssertStatusAsync($"inventory-audit/{closed.Id}", withMfa, HttpStatusCode.NoContent, ct);
        await api.AssertStatusAsync($"reports/{Guid.NewGuid()}", withMfa, HttpStatusCode.Forbidden, ct);
        await api.AssertStatusAsync($"adjust-inventory/{active.Id}", withMfa, HttpStatusCode.NoContent, ct);
        await api.AssertStatusAsync($"cancel-order/{unassigned.Id}", withMfa, HttpStatusCode.Forbidden, ct);
        await api.AssertStatusAsync($"cancel-order/{closed.Id}", withMfa, HttpStatusCode.Forbidden, ct);
        await api.AssertStatusAsync($"adjust-inventory/{closed.Id}", withMfa, HttpStatusCode.Forbidden, ct);
        await api.AssertStatusAsync($"reports/{closed.Id}", api.Token(staff.IdentitySubject), HttpStatusCode.Forbidden, ct);
    });

    [Fact]
    public Task UnauthenticatedUnknownAndDisabledAccountsCannotUseProtectedPolicies() => RunAsync(async (db, api, ct) =>
    {
        var store = MakeStore("NORTH");
        var disabled = User("disabled-admin", isAdmin: true, disabled: true);
        db.AddRange(store, disabled, Membership(disabled, store, StoreRoles.Manager));
        await db.SaveChangesAsync(ct);

        await api.AssertStatusAsync($"store-read/{store.Id}", null, HttpStatusCode.Unauthorized, ct);
        foreach (var token in new[] { api.Token("unknown", mfa: true), api.Token(disabled.IdentitySubject, mfa: true) })
        {
            await api.AssertStatusAsync("account", token, HttpStatusCode.Forbidden, ct);
            await api.AssertStatusAsync("manage-products", token, HttpStatusCode.Forbidden, ct);
            await api.AssertStatusAsync($"store-read/{store.Id}", token, HttpStatusCode.Forbidden, ct);
            await api.AssertStatusAsync($"confirm-order/{store.Id}", token, HttpStatusCode.Forbidden, ct);
        }
    });

    [Fact]
    public Task LiveStoreEndpointsDenyOtherStoreEvenForExistingOrderAndInventory() => RunAsync(async (db, api, ct) =>
    {
        var data = await SeedStoreResourcesAsync(db, ct);
        var token = api.Token(data.Staff.IdentitySubject);
        var north = $"/api/v1/stores/{data.North.Id}";
        var south = $"/api/v1/stores/{data.South.Id}";

        foreach (var path in new[] { south, $"{south}/inventory/{data.Product.Id}", $"{south}/orders/{data.SouthOrder.Id}?storeId={data.North.Id}" })
        {
            using var denied = await api.SendAsync(HttpMethod.Get, path, token, ct);
            await AssertForbiddenAsync(denied, ct);
        }

        using var store = await api.SendAsync(HttpMethod.Get, north, token, ct);
        using var balance = await api.SendAsync(HttpMethod.Get, $"{north}/inventory/{data.Product.Id}?storeId={data.South.Id}", token, ct);
        using var order = await api.SendAsync(HttpMethod.Get, $"{north}/orders/{data.NorthOrder.Id}", token, ct);
        Assert.Equal(HttpStatusCode.OK, store.StatusCode);
        Assert.Equal(HttpStatusCode.OK, balance.StatusCode);
        Assert.Equal(HttpStatusCode.OK, order.StatusCode);
        Assert.True(balance.Headers.CacheControl?.NoStore);
        using var inventoryBody = JsonDocument.Parse(await balance.Content.ReadAsStringAsync(ct));
        Assert.Equal(data.North.Id, inventoryBody.RootElement.GetProperty("storeId").GetGuid());
        Assert.Equal(5, inventoryBody.RootElement.GetProperty("available").GetInt32());
        using var orderBody = JsonDocument.Parse(await order.Content.ReadAsStringAsync(ct));
        Assert.Equal(data.NorthOrder.Id, orderBody.RootElement.GetProperty("id").GetGuid());
        Assert.Equal("reserved", orderBody.RootElement.GetProperty("status").GetString());
        var item = Assert.Single(orderBody.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(data.Product.Sku, item.GetProperty("sku").GetString());

        using var wrongParent = await api.SendAsync(HttpMethod.Get, $"{north}/orders/{data.SouthOrder.Id}", token, ct);
        using var missingChild = await api.SendAsync(HttpMethod.Get, $"{north}/orders/{Guid.NewGuid()}", token, ct);
        Assert.Equal(HttpStatusCode.NotFound, wrongParent.StatusCode);
        Assert.Equal(missingChild.StatusCode, wrongParent.StatusCode);
    });

    [Fact]
    public Task AnalyticsRejectsAnyUnauthorizedStoreInTheBodyAndReturnsOnlyAuthorizedRows() => RunAsync(async (db, api, ct) =>
    {
        var data = await SeedStoreResourcesAsync(db, ct);
        var token = api.Token(data.Staff.IdentitySubject);
        const string path = "/api/v1/analytics/orders/summary";
        var from = CreatedAt.AddMinutes(-1);
        var to = CreatedAt.AddMinutes(1);

        foreach (var ids in new[] { new[] { data.South.Id }, new[] { data.North.Id, data.South.Id }, new[] { data.North.Id, Guid.NewGuid() } })
        {
            using var denied = await api.SendAsync(HttpMethod.Post, path, token, ct, new { storeIds = ids, from, to });
            await AssertForbiddenAsync(denied, ct);
        }

        using var allowed = await api.SendAsync(HttpMethod.Post, path, token, ct, new { storeIds = new[] { data.North.Id }, from, to });
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        using var body = JsonDocument.Parse(await allowed.Content.ReadAsStringAsync(ct));
        var row = Assert.Single(body.RootElement.EnumerateArray());
        Assert.Equal(data.North.Id, row.GetProperty("storeId").GetGuid());
        Assert.Equal(1, row.GetProperty("pending").GetInt64());

        var southAccess = Membership(data.Staff, data.South, StoreRoles.Associate);
        db.StoreMemberships.Add(southAccess);
        await db.SaveChangesAsync(ct);
        var bothStores = new { storeIds = new[] { data.North.Id, data.South.Id }, from, to };
        using var joint = await api.SendAsync(HttpMethod.Post, path, token, ct, bothStores);
        Assert.Equal(HttpStatusCode.OK, joint.StatusCode);
        using var jointBody = JsonDocument.Parse(await joint.Content.ReadAsStringAsync(ct));
        Assert.Equal(bothStores.storeIds, jointBody.RootElement.EnumerateArray().Select(summary => summary.GetProperty("storeId").GetGuid()));

        southAccess.RevokedAt = CreatedAt.AddMinutes(1);
        await db.SaveChangesAsync(ct);
        using var revoked = await api.SendAsync(HttpMethod.Post, path, token, ct, bothStores);
        await AssertForbiddenAsync(revoked, ct);
    });

    private static async Task AssertForbiddenAsync(HttpResponseMessage response, CancellationToken ct)
    {
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        Assert.Equal("forbidden", problem.RootElement.GetProperty("code").GetString());
        Assert.False(problem.RootElement.TryGetProperty("storeId", out _));
        Assert.False(problem.RootElement.TryGetProperty("pending", out _));
    }

    private static async Task<StoreResources> SeedStoreResourcesAsync(RetailFlowDbContext db, CancellationToken ct)
    {
        var north = MakeStore("NORTH");
        var south = MakeStore("SOUTH");
        var staff = User("associate");
        var otherStaff = User("south-associate");
        var product = new Product(Guid.NewGuid(), "SKU-01", "Product", null, 1m, CreatedAt);
        var northInventory = new InventoryBalance(north.Id, product.Id, CreatedAt, onHand: 6, reserved: 1);
        var southInventory = new InventoryBalance(south.Id, product.Id, CreatedAt, onHand: 21, reserved: 1);
        var northOrder = new Order(Guid.NewGuid(), north.Id, staff.Id, CreatedAt, CreatedAt.AddMinutes(15), [new OrderItem(product.Id, 1, 1m)]);
        var southOrder = new Order(Guid.NewGuid(), south.Id, otherStaff.Id, CreatedAt, CreatedAt.AddMinutes(15), [new OrderItem(product.Id, 1, 1m)]);
        db.AddRange(north, south, staff, otherStaff, product, Membership(staff, north, StoreRoles.Associate),
            Membership(otherStaff, south, StoreRoles.Associate), northInventory, southInventory, northOrder, southOrder,
            new StockReservation(northOrder, northInventory), new StockReservation(southOrder, southInventory));
        await db.SaveChangesAsync(ct);
        return new StoreResources(north, south, staff, product, northOrder, southOrder);
    }

    private sealed record StoreResources(Store North, Store South, UserAccount Staff, Product Product, Order NorthOrder, Order SouthOrder);

    private Task RunAsync(Func<RetailFlowDbContext, PolicyApi, CancellationToken, Task> test, IInterceptor? interceptor = null,
        int? maxPoolSize = null, TimeSpan? testTimeout = null, Action<IServiceCollection>? configureServices = null) =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync(ct);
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
                    services.AddSingleton<IStartupFilter, PolicyEndpointFilter>();
                    if (interceptor is not null)
                    {
                        services.ConfigureDbContext<RetailFlowDbContext>(builder => builder.AddInterceptors(interceptor));
                    }

                    configureServices?.Invoke(services);
                });
            });
            using var client = factory.CreateClient();
            await test(db, new PolicyApi(client, new RsaSecurityKey(signingKey) { KeyId = KeyId }), ct);
        }, maxPoolSize, testTimeout);

    private static UserAccount User(string subject, bool isAdmin = false, bool disabled = false) => new()
    {
        Id = Guid.NewGuid(),
        IdentityIssuer = Issuer,
        IdentitySubject = subject,
        IsAdmin = isAdmin,
        CreatedAt = CreatedAt,
        DisabledAt = disabled ? CreatedAt : null
    };

    private static Store MakeStore(string code) => new(Guid.NewGuid(), code, code, "Tampa", "FL", "US", CreatedAt);

    private static StoreMembership Membership(UserAccount user, Store store, string role) => new()
    {
        UserId = user.Id,
        StoreId = store.Id,
        Role = role,
        GrantedAt = CreatedAt
    };

    private sealed class PolicyApi(HttpClient client, RsaSecurityKey signingKey)
    {
        public string Token(string subject, bool mfa = false) => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            Claims = new Dictionary<string, object> { ["sub"] = subject, ["roles"] = "admin", ["acr"] = mfa ? AdminAcr : "0" },
            SigningCredentials = new SigningCredentials(signingKey, SecurityAlgorithms.RsaSha256)
        });

        public async Task AssertStatusAsync(string path, string? token, HttpStatusCode expected, CancellationToken ct)
        {
            using var response = await SendAsync(HttpMethod.Get, Prefix + path, token, ct);
            Assert.True(response.StatusCode == expected, $"{path}: expected {expected}, got {response.StatusCode}.");
        }

        public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? token, CancellationToken ct,
            object? body = null, string? idempotencyKey = null)
        {
            using var request = new HttpRequestMessage(method, path);
            if (token is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            if (idempotencyKey is not null)
            {
                request.Headers.Add("Idempotency-Key", idempotencyKey);
            }

            if (body is not null)
            {
                request.Content = body as HttpContent ?? JsonContent.Create(body);
            }

            return await client.SendAsync(request, ct);
        }
    }

    private sealed class PolicyEndpointFilter : IStartupFilter
    {
        private static readonly Dictionary<string, string> Policies = new()
        {
            ["account"] = "Authenticated",
            ["manage-stores"] = "AdminOnly",
            ["manage-products"] = "AdminOnly",
            ["store-read"] = "StoreRead",
            ["reports"] = "StoreRead",
            ["adjust-inventory"] = "InventoryWrite",
            ["create-order"] = "OrderWrite",
            ["confirm-order"] = "OrderWrite",
            ["cancel-order"] = "OrderWrite",
            ["inventory-audit"] = "InventoryAuditRead"
        };

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((HttpContext context, RequestDelegate continuePipeline) =>
            {
                if (context.Request.Path.StartsWithSegments(Prefix.TrimEnd('/'), out var remaining))
                {
                    var segments = remaining.Value!.TrimStart('/').Split('/', 2);
                    if (Policies.TryGetValue(segments[0], out var policy))
                    {
                        if (segments.Length == 2)
                        {
                            context.Request.RouteValues["storeId"] = segments[1];
                        }

                        context.SetEndpoint(new Endpoint(static http => Results.NoContent().ExecuteAsync(http),
                            new EndpointMetadataCollection(new AuthorizeAttribute(policy)), segments[0]));
                    }
                }

                return continuePipeline(context);
            });
            next(app);
        };
    }
}
