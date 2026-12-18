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
using Npgsql;
using RetailFlow.Application.Access;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Infrastructure.Persistence.Entities;
using Xunit;

namespace RetailFlow.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
[Trait("Category", "PostgreSql")]
public sealed class StoreLifecycleTests(PostgreSqlTestDatabase database)
{
    private const string Issuer = "https://identity.invalid/store-lifecycle/";
    private const string Audience = "retailflow-store-lifecycle-tests";
    private const string KeyId = "store-lifecycle-test-key";
    private const string AdminAcr = "urn:retailflow:acr:mfa";
    private const string Reports = "/api/v1/analytics/orders/summary";
    private const string InactiveConstraint = "ck_store_active_for_operations";
    private static readonly DateTime CreatedAt = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public Task PatchEditsSuppliedFieldsClearsRegionAndKeepsRepeatedUpdatesStable() => RunAsync(async (db, api, ct) =>
    {
        var fixture = await SeedAsync(db, ct);
        var token = api.Token(fixture.Admin.IdentitySubject, mfa: true);
        var path = StorePath(fixture.Store.Id);
        var patch = new { name = " North Annex ", region = (string?)null, countryCode = " ca " };
        using var response = await api.SendAsync(HttpMethod.Patch, path, token, ct, patch);
        using var body = await ReadSuccessAsync(response, ct);
        Assert.Equal("North Annex", body.RootElement.GetProperty("name").GetString());
        Assert.Equal("Tampa", body.RootElement.GetProperty("city").GetString());
        Assert.Equal("CA", body.RootElement.GetProperty("countryCode").GetString());
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("region").ValueKind);
        Assert.True(body.RootElement.GetProperty("isActive").GetBoolean());
        Assert.Equal("NORTH", body.RootElement.GetProperty("code").GetString());
        Assert.Equal(CreatedAt, body.RootElement.GetProperty("createdAt").GetDateTime());

        var stored = await db.Stores.AsNoTracking().SingleAsync(ct);
        Assert.Equal(("North Annex", "Tampa", "CA", null), (stored.Name, stored.City, stored.CountryCode, stored.Region));
        Assert.True(stored.UpdatedAtUtc > CreatedAt);
        using var repeat = await api.SendAsync(HttpMethod.Patch, path, token, ct, patch);
        using var repeatBody = await ReadSuccessAsync(repeat, ct);
        Assert.Equal(stored.UpdatedAtUtc, repeatBody.RootElement.GetProperty("updatedAt").GetDateTime());
        Assert.Equal(stored.UpdatedAtUtc, (await db.Stores.AsNoTracking().SingleAsync(ct)).UpdatedAtUtc);
    });

    [Fact]
    public Task PatchRejectsUnauthorizedInvalidAndMissingStoreRequests() => RunAsync(async (db, api, ct) =>
    {
        var fixture = await SeedAsync(db, ct);
        var token = api.Token(fixture.Admin.IdentitySubject, mfa: true);
        var path = StorePath(fixture.Store.Id);
        var patch = new { isActive = false };
        using var anonymous = await api.SendAsync(HttpMethod.Patch, path, null, ct, patch);
        await AssertProblemAsync(anonymous, HttpStatusCode.Unauthorized, "authentication-required", ct);
        foreach (var denied in new[] { api.Token(fixture.Staff.IdentitySubject, mfa: true), api.Token(fixture.Admin.IdentitySubject) })
        {
            using var response = await api.SendAsync(HttpMethod.Patch, path, denied, ct, patch);
            await AssertProblemAsync(response, HttpStatusCode.Forbidden, "forbidden", ct);
        }

        foreach (var invalid in new object[] { new { }, new { city = " ", isActive = false }, new { name = (string?)null, isActive = false },
                     new { isActive = (bool?)null }, new { code = "RENAMED" } })
        {
            using var response = await api.SendAsync(HttpMethod.Patch, path, token, ct, invalid);
            await AssertProblemAsync(response, HttpStatusCode.BadRequest, "validation-failed", ct);
        }

        using var missing = await api.SendAsync(HttpMethod.Patch, StorePath(Guid.NewGuid()), token, ct, patch);
        await AssertProblemAsync(missing, HttpStatusCode.NotFound, "not-found", ct);
        var unchanged = await db.Stores.AsNoTracking().SingleAsync(ct);
        Assert.True(unchanged.IsActive);
        Assert.Equal(CreatedAt, unchanged.UpdatedAtUtc);
    });

    [Fact]
    public Task DisabledStoreRejectsNewWorkAndRetainsReservationsAndHistoryUntilNormalExpiry() => RunAsync(async (db, api, ct) =>
    {
        var fixture = await SeedAsync(db, ct);
        var adminToken = api.Token(fixture.Admin.IdentitySubject, mfa: true);
        var staffToken = api.Token(fixture.Staff.IdentitySubject);
        var path = StorePath(fixture.Store.Id);
        var orderPath = $"{path}/orders/{fixture.Order.Id}";
        var report = new { storeIds = new[] { fixture.Store.Id }, from = CreatedAt, to = CreatedAt.AddDays(1) };

        using var disabled = await api.SendAsync(HttpMethod.Patch, path, adminToken, ct, new { isActive = false });
        using var disabledBody = await ReadSuccessAsync(disabled, ct);
        Assert.False(disabledBody.RootElement.GetProperty("isActive").GetBoolean());
        Assert.Equal("FL", disabledBody.RootElement.GetProperty("region").GetString());
        using var staffRead = await api.SendAsync(HttpMethod.Get, orderPath, staffToken, ct);
        await AssertProblemAsync(staffRead, HttpStatusCode.Forbidden, "forbidden", ct);
        using var adminRead = await api.SendAsync(HttpMethod.Get, orderPath, adminToken, ct);
        Assert.Equal(HttpStatusCode.OK, adminRead.StatusCode);
        using var staffReport = await api.SendAsync(HttpMethod.Post, Reports, staffToken, ct, report);
        await AssertProblemAsync(staffReport, HttpStatusCode.Forbidden, "forbidden", ct);
        using var adminReport = await api.SendAsync(HttpMethod.Post, Reports, adminToken, ct, report);
        using var adminReportBody = await ReadSuccessAsync(adminReport, ct);
        Assert.Equal(1, Assert.Single(adminReportBody.RootElement.EnumerateArray()).GetProperty("pending").GetInt64());

        db.ChangeTracker.Clear();
        var reservation = await db.StockReservations.AsNoTracking().SingleAsync(ct);
        Assert.Equal(StockReservationState.Active, reservation.State);
        Assert.Equal(fixture.Order.ExpiresAtUtc, reservation.ExpiresAtUtc);
        Assert.Equal(3, (await db.Inventory.AsNoTracking().SingleAsync(ct)).Reserved);

        db.Orders.Add(NewOrder(fixture.Store.Id, fixture.Staff.Id, fixture.Product.Id));
        await AssertInactiveWriteAsync(db, ct);
        foreach (var kind in new[] { InventoryMovementKind.Receipt, InventoryMovementKind.Correction })
        {
            var stock = await db.Inventory.SingleAsync(ct);
            stock.ApplyMovement(Guid.NewGuid(), kind, 1, "Test adjustment", Guid.NewGuid(), CreatedAt.AddMinutes(1), fixture.Staff.Id);
            await AssertInactiveWriteAsync(db, ct);
        }

        var manual = await db.Orders.SingleAsync(ct);
        manual.Cancel(fixture.Staff.Id, CreatedAt.AddMinutes(1));
        await AssertInactiveWriteAsync(db, ct);
        Assert.Equal(10, (await db.Inventory.AsNoTracking().SingleAsync(ct)).OnHand);
        Assert.False(await db.InventoryMovements.AnyAsync(ct));

        var expired = await db.Orders.SingleAsync(ct);
        expired.Expire(expired.ExpiresAtUtc);
        var balance = await db.Inventory.SingleAsync(ct);
        balance.ApplyMovement(Guid.NewGuid(), InventoryMovementKind.Release, 3, null, Guid.NewGuid(), expired.ExpiresAtUtc,
            workerName: "expiry-worker");
        await db.SaveChangesAsync(ct);
        Assert.Equal((10, 0), (balance.OnHand, balance.Reserved));
        Assert.Equal(StockReservationState.Released, (await db.StockReservations.AsNoTracking().SingleAsync(ct)).State);
        using var historical = await api.SendAsync(HttpMethod.Post, Reports, adminToken, ct, report);
        using var historicalBody = await ReadSuccessAsync(historical, ct);
        Assert.Equal(1, Assert.Single(historicalBody.RootElement.EnumerateArray()).GetProperty("expired").GetInt64());

        using var active = await api.SendAsync(HttpMethod.Patch, path, adminToken, ct, new { isActive = true });
        using var activeBody = await ReadSuccessAsync(active, ct);
        Assert.True(activeBody.RootElement.GetProperty("isActive").GetBoolean());
        using var restored = await api.SendAsync(HttpMethod.Get, orderPath, staffToken, ct);
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        db.Orders.Add(NewOrder(fixture.Store.Id, fixture.Staff.Id, fixture.Product.Id));
        await db.SaveChangesAsync(ct);
        Assert.Equal(2, await db.Orders.CountAsync(ct));
    });

    [Fact]
    public Task AStaleStoreUpdateCannotClobberACommittedDeactivation() => database.RunAsync(async (options, ct) =>
    {
        await using var first = new RetailFlowDbContext(options);
        await first.Database.MigrateAsync(ct);
        var fixture = await SeedAsync(first, ct);
        await using var stale = new RetailFlowDbContext(options);
        var oldStore = await stale.Stores.SingleAsync(ct);
        fixture.Store.SetActive(false, CreatedAt.AddMinutes(1));
        await first.SaveChangesAsync(ct);

        oldStore.UpdateDetails("Stale edit", oldStore.City, oldStore.Region, oldStore.CountryCode, CreatedAt.AddMinutes(2));
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => stale.SaveChangesAsync(ct));
        var current = await first.Stores.AsNoTracking().SingleAsync(ct);
        Assert.False(current.IsActive);
        Assert.Equal("North", current.Name);
    });

    [Fact]
    public Task AnOrderRacingDeactivationWaitsAndThenSeesTheDisabledStore() => database.RunAsync(async (options, ct) =>
    {
        await using var db = new RetailFlowDbContext(options);
        await db.Database.MigrateAsync(ct);
        var fixture = await SeedAsync(db, ct);
        await using var admin = new NpgsqlConnection(db.Database.GetConnectionString());
        await using var intake = new NpgsqlConnection(db.Database.GetConnectionString());
        await admin.OpenAsync(ct);
        await intake.OpenAsync(ct);
        await using var transaction = await admin.BeginTransactionAsync(ct);
        await using var disable = new NpgsqlCommand("UPDATE retailflow.stores SET is_active = false WHERE id = $1", admin, transaction);
        disable.Parameters.AddWithValue(fixture.Store.Id);
        Assert.Equal(1, await disable.ExecuteNonQueryAsync(ct));

        await using var insert = new NpgsqlCommand("""
            INSERT INTO retailflow.orders (id, store_id, created_by_user_id, status, currency, total_amount, created_at, expires_at)
            VALUES ($1, $2, $3, 'pending', 'USD', 3, $4, $5)
            """, intake);
        insert.Parameters.AddWithValue(Guid.NewGuid());
        insert.Parameters.AddWithValue(fixture.Store.Id);
        insert.Parameters.AddWithValue(fixture.Staff.Id);
        insert.Parameters.AddWithValue(CreatedAt);
        insert.Parameters.AddWithValue(CreatedAt.AddMinutes(15));
        var pending = insert.ExecuteNonQueryAsync(ct);
        await using var probe = new NpgsqlCommand("SELECT pg_backend_pid() = ANY(pg_blocking_pids($1))", admin, transaction);
        probe.Parameters.AddWithValue(intake.ProcessID);
        var blocked = false;
        for (var attempt = 0; attempt < 100 && !pending.IsCompleted; attempt++)
        {
            if (await probe.ExecuteScalarAsync(ct) is true)
            {
                blocked = true;
                break;
            }

            await Task.Delay(25, ct);
        }

        await transaction.CommitAsync(ct);
        var rejected = await Assert.ThrowsAsync<PostgresException>(() => pending);
        Assert.True(blocked, "Expected order intake to wait on the store's row lock.");
        Assert.Equal(InactiveConstraint, rejected.ConstraintName);
        Assert.Equal(1, await db.Orders.CountAsync(ct));
    });

    private Task RunAsync(Func<RetailFlowDbContext, StoreApi, CancellationToken, Task> test) =>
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
                    services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, bearer =>
                        bearer.BackchannelHttpHandler = new OidcTestBackchannel(Issuer, Issuer, KeyId, signingKey.ExportParameters(false))));
            });
            using var client = factory.CreateClient();
            await test(db, new StoreApi(client, new RsaSecurityKey(signingKey) { KeyId = KeyId }), ct);
        });

    private static async Task<Fixture> SeedAsync(RetailFlowDbContext db, CancellationToken ct)
    {
        var store = new Store(Guid.NewGuid(), "NORTH", "North", "Tampa", "FL", "US", CreatedAt);
        var product = new Product(Guid.NewGuid(), "SKU-01", "Product", null, 1m, CreatedAt);
        var admin = MakeUser("admin", true);
        var staff = MakeUser("manager", false);
        var inventory = new InventoryBalance(store.Id, product.Id, CreatedAt, onHand: 10, reserved: 3);
        var order = NewOrder(store.Id, staff.Id, product.Id);
        db.AddRange(store, product, admin, staff, inventory, order, new StockReservation(order, inventory), new StoreMembership
        {
            UserId = staff.Id,
            StoreId = store.Id,
            Role = StoreRoles.Manager,
            GrantedAt = CreatedAt
        });
        await db.SaveChangesAsync(ct);
        return new Fixture(store, product, admin, staff, order);
    }

    private static UserAccount MakeUser(string subject, bool isAdmin) => new()
    {
        Id = Guid.NewGuid(),
        IdentityIssuer = Issuer,
        IdentitySubject = subject,
        IsAdmin = isAdmin,
        CreatedAt = CreatedAt
    };

    private static Order NewOrder(Guid storeId, Guid actorId, Guid productId) =>
        new(Guid.NewGuid(), storeId, actorId, CreatedAt, CreatedAt.AddMinutes(15), [new OrderItem(productId, 3, 1m)]);

    private static async Task AssertInactiveWriteAsync(RetailFlowDbContext db, CancellationToken ct)
    {
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(ct));
        var violation = Assert.IsType<PostgresException>(error.InnerException);
        Assert.Equal(PostgresErrorCodes.CheckViolation, violation.SqlState);
        Assert.Equal(InactiveConstraint, violation.ConstraintName);
        db.ChangeTracker.Clear();
    }

    private static async Task<JsonDocument> ReadSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code, CancellationToken ct)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        Assert.Equal(code, problem.RootElement.GetProperty("code").GetString());
    }

    private static string StorePath(Guid id) => $"/api/v1/stores/{id}";

    private sealed record Fixture(Store Store, Product Product, UserAccount Admin, UserAccount Staff, Order Order);

    private sealed class StoreApi(HttpClient client, RsaSecurityKey key)
    {
        public string Token(string subject, bool mfa = false) => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            Claims = new Dictionary<string, object> { ["sub"] = subject, ["roles"] = "admin", ["acr"] = mfa ? AdminAcr : "0" },
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256)
        });

        public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? token, CancellationToken ct, object? body = null)
        {
            using var request = new HttpRequestMessage(method, path);
            if (token is not null)
            {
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
