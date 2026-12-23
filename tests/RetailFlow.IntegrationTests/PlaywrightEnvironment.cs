using System.Text.Json;
using System.Text.Json.Nodes;
using RetailFlow.Application.Access;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Infrastructure.Persistence.Entities;
using static RetailFlow.IntegrationTests.IsolatedApiEnvironment;

namespace RetailFlow.IntegrationTests;

// One invocation owns a complete disposable environment for a single browser test.
// No connection strings, existing virtual hosts or development accounts are accepted.
internal static class PlaywrightEnvironment
{
    private const string Origin = "http://127.0.0.1:4176";
    private const string Client = "retailflow-web-e2e";
    private const string Manager = "e2e-manager";
    private const string Associate = "e2e-associate";
    private const string Viewer = "e2e-viewer";
    private const string Admin = "e2e-admin";
    private static readonly Guid AdminSubject = new("10000000-0000-4000-8000-000000000003");
    private sealed record Login(string Password, string OtpKey);
    private sealed record Credentials(Login Admin, Login Manager, Login Viewer, Login Associate);
    private static readonly Guid AssociateSubject = new("10000000-0000-4000-8000-000000000004");
    private static readonly Guid ManagerSubject = new("10000000-0000-4000-8000-000000000001");
    private static readonly Guid ViewerSubject = new("10000000-0000-4000-8000-000000000002");

    public static async Task<int> RunAsync()
    {
        using var input = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var credentials = JsonSerializer.Deserialize<Credentials>(await Console.In.ReadLineAsync(input.Token) ?? "", JsonSerializerOptions.Web)
            ?? throw new InvalidOperationException("Missing ephemeral login secrets.");
        return await IsolatedApiEnvironment.RunAsync(CreateRealm(credentials), ServeAsync);
    }

    private static async Task<int> ServeAsync(IsolatedApiEnvironment host)
    {
        var seed = await SeedAsync(host.Database, host.Issuer, CancellationToken.None);
        Console.WriteLine("PLAYWRIGHT_READY " + JsonSerializer.Serialize(new
        {
            api = host.Address,
            issuer = host.Issuer,
            origin = Origin,
            clientId = Client,
            audience = Audience,
            spki = host.Spki,
            admin = Admin,
            manager = Manager,
            associate = Associate,
            viewer = Viewer,
            seed
        }));
        // The parent closes stdin on success or failure. EOF also handles an interrupted Playwright worker.
        await Console.In.ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(10));
        return 0;
    }

    private static byte[] CreateRealm(Credentials credentials)
    {
        using var stream = typeof(PlaywrightEnvironment).Assembly.GetManifestResourceStream("RetailFlow.Tests.Realm.json")!;
        var realm = JsonNode.Parse(stream)!.AsObject();
        realm["realm"] = Realm;
        realm["displayName"] = "RetailFlow browser tests";
        realm.Remove("smtpServer");
        realm["resetPasswordAllowed"] = false;
        // Only a completed password + OTP flow earns level 2. Keycloak computes the
        // ACR from the flow, independently of the application's database grants.
        realm["otpPolicyAlgorithm"] = "HmacSHA256";
        realm["browserFlow"] = "test-browser";
        realm["authenticatorConfig"] = JsonNode.Parse("""
            [{"alias":"otp-level","config":{"loa-condition-level":"2","loa-max-age":"0"}}]
            """);
        realm["authenticationFlows"] = JsonNode.Parse("""
            [
              {
                "alias":"test-browser","providerId":"basic-flow","topLevel":true,"builtIn":false,
                "authenticationExecutions":[
                  {"authenticator":"auth-username-password-form","requirement":"REQUIRED","priority":10,"authenticatorFlow":false},
                  {"flowAlias":"test-otp","requirement":"CONDITIONAL","priority":20,"authenticatorFlow":true}
                ]
              },
              {
                "alias":"test-otp","providerId":"basic-flow","topLevel":false,"builtIn":false,
                "authenticationExecutions":[
                  {"authenticator":"conditional-level-of-authentication","authenticatorConfig":"otp-level","requirement":"REQUIRED","priority":10,"authenticatorFlow":false},
                  {"authenticator":"auth-otp-form","requirement":"REQUIRED","priority":20,"authenticatorFlow":false}
                ]
              }
            ]
            """);
        var client = realm["clients"]!.AsArray().Single()!;
        client["clientId"] = Client;
        client["redirectUris"] = new JsonArray($"{Origin}/auth/callback");
        client["webOrigins"] = new JsonArray(Origin);
        client["attributes"]!["post.logout.redirect.uris"] = $"{Origin}/signed-out";
        client["attributes"]!["minimum.acr.value"] = "2";
        client["defaultClientScopes"]!.AsArray().Add("acr");
        var audience = client["protocolMappers"]!.AsArray().Single(item => item!["protocolMapper"]!.GetValue<string>() == "oidc-audience-mapper");
        audience!["config"]!["included.custom.audience"] = Audience;
        realm["users"] = JsonSerializer.SerializeToNode(new[]
        {
            User(AdminSubject, Admin, credentials.Admin),
            User(ManagerSubject, Manager, credentials.Manager),
            User(AssociateSubject, Associate, credentials.Associate),
            User(ViewerSubject, Viewer, credentials.Viewer)
        });
        return JsonSerializer.SerializeToUtf8Bytes(realm);

        object User(Guid id, string username, Login login) => new
        {
            id,
            username,
            firstName = "Test",
            lastName = username,
            email = $"{username}@retailflow.invalid",
            emailVerified = true,
            enabled = true,
            credentials = new object[]
            {
                new { type = "password", value = login.Password, temporary = false },
                new
                {
                    type = "otp",
                    secretData = JsonSerializer.Serialize(new { value = login.OtpKey }),
                    credentialData = JsonSerializer.Serialize(new { subType = "totp", digits = 6, period = 30, algorithm = "HmacSHA256" })
                }
            }
        };
    }

    private static async Task<object> SeedAsync(RetailFlowDbContext db, string issuer, CancellationToken ct)
    {
        var created = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var north = new Store(SeedId.Store("NORTH"), "NORTH", "Harbor North", "Tampa", "FL", "US", created);
        var south = new Store(SeedId.Store("SOUTH"), "SOUTH", "Harbor South", "Tampa", "FL", "US", created);
        var mug = new Product(SeedId.Product("MUG-01"), "MUG-01", "Stoneware mug", null, 12.35m, created);
        var tea = new Product(SeedId.Product("TEA-02"), "TEA-02", "Jasmine tea", null, 4.20m, created);
        var manager = Account(ManagerSubject);
        var associate = Account(AssociateSubject);
        var viewer = Account(ViewerSubject);
        var admin = Account(AdminSubject);
        admin.IsAdmin = true;
        db.AddRange(north, south, mug, tea, manager, viewer, admin, associate,
            Grant(associate, north, StoreRoles.Associate),
            Grant(manager, north, StoreRoles.Manager), Grant(manager, south, StoreRoles.Manager), Grant(viewer, north, StoreRoles.Viewer),
            new InventoryBalance(north.Id, mug.Id, created, onHand: 8), new InventoryBalance(north.Id, tea.Id, created, onHand: 12),
            new InventoryBalance(south.Id, mug.Id, created, onHand: 0), new InventoryBalance(south.Id, tea.Id, created, onHand: 5));
        await db.SaveChangesAsync(ct);
        return new
        {
            north = new { id = north.Id, name = north.Name },
            south = new { id = south.Id, name = south.Name },
            mug = new { id = mug.Id, sku = mug.Sku, name = mug.Name },
            tea = new { id = tea.Id, sku = tea.Sku, name = tea.Name }
        };

        UserAccount Account(Guid subject) => new()
        {
            Id = SeedId.User(issuer, subject.ToString()),
            IdentityIssuer = issuer,
            IdentitySubject = subject.ToString(),
            CreatedAt = created
        };
        StoreMembership Grant(UserAccount user, Store store, string role) => new()
        {
            UserId = user.Id,
            StoreId = store.Id,
            Role = role,
            GrantedAt = created
        };
    }
}
