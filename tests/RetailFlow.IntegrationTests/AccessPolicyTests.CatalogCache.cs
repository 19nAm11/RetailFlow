using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using RetailFlow.Application.Catalog;
using RetailFlow.Infrastructure.Configuration;
using StackExchange.Redis;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    [Fact]
    public async Task CatalogCacheHandlesMissHitExpiryAndCommittedInvalidation()
    {
        await using var redis = await StartCatalogRedisAsync();
        var endpoint = RedisEndpoint(redis);
        using var inspector = await ConnectionMultiplexer.ConnectAsync(endpoint);
        var cacheDb = inspector.GetDatabase();
        var cacheNamespace = Guid.NewGuid().ToString("N");
        var race = new CatalogReadRace();

        await RunAsync(async (db, api, ct) =>
        {
            var resources = await SeedStoreResourcesAsync(db, ct);
            var admin = User("cache-admin", isAdmin: true);
            db.UserAccounts.Add(admin);
            await db.SaveChangesAsync(ct);
            var productId = resources.Product.Id;
            var key = $"retailflow:{cacheNamespace}:catalog:v1:{{product:{productId:D}}}:summary";
            var path = StoreProductPath(resources.North.Id, productId);
            var staffToken = api.Token(resources.Staff.IdentitySubject);
            var adminToken = api.Token(admin.IdentitySubject, mfa: true);

            Assert.False(await cacheDb.KeyExistsAsync(key));
            await WaitForBrokerOutagePhaseAsync("catalog cache fill", async token =>
            {
                using var miss = await api.SendAsync(HttpMethod.Get, path, staffToken, token);
                Assert.Equal(HttpStatusCode.OK, miss.StatusCode);
                Assert.True(miss.Headers.CacheControl?.NoStore);
                Assert.Equal(resources.Product.Name, (await miss.Content.ReadFromJsonAsync<StoreProductSummary>(token))!.Name);
                return await cacheDb.KeyExistsAsync(key);
            }, filled => filled, ct);
            var lifetime = await cacheDb.KeyTimeToLiveAsync(key);
            Assert.InRange(lifetime!.Value, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(60));

            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE retailflow.products SET name = 'Committed outside API' WHERE id = {productId}", ct);
            using var hit = await api.SendAsync(HttpMethod.Get, path, staffToken, ct);
            Assert.Equal(HttpStatusCode.OK, hit.StatusCode);
            Assert.Equal(resources.Product.Name, (await hit.Content.ReadFromJsonAsync<StoreProductSummary>(ct))!.Name);
            using var denied = await api.SendAsync(HttpMethod.Get, StoreProductPath(resources.South.Id, productId), staffToken, ct);
            await AssertForbiddenAsync(denied, ct);

            await cacheDb.KeyExpireAsync(key, TimeSpan.FromMilliseconds(100));
            await WaitForBrokerOutagePhaseAsync("catalog cache expiry", _ => cacheDb.KeyExistsAsync(key), exists => !exists, ct);
            Assert.Equal("Committed outside API", await ReadNameAsync());

            await cacheDb.StringSetAsync(key, "{invalid JSON", TimeSpan.FromMinutes(1));
            Assert.Equal("Committed outside API", await ReadNameAsync());
            Assert.Contains("Committed outside API", (string?)await cacheDb.StringGetAsync(key));

            using var patch = await api.SendAsync(HttpMethod.Patch, $"/api/v1/products/{productId}",
                adminToken, ct, new { name = "Renamed through API" });
            Assert.Equal(HttpStatusCode.OK, patch.StatusCode);
            Assert.StartsWith("!", (string?)await cacheDb.StringGetAsync(key));
            Assert.Equal("Renamed through API", await ReadNameAsync());

            await cacheDb.KeyDeleteAsync(key);
            race.Arm();
            var slowRead = ReadNameAsync();
            try
            {
                await race.ReadStarted.WaitAsync(TimeSpan.FromSeconds(10), ct);
                using var rename = await api.SendAsync(HttpMethod.Patch, $"/api/v1/products/{productId}", adminToken, ct,
                    new { name = "Latest name" });
                Assert.Equal(HttpStatusCode.OK, rename.StatusCode);
            }
            finally
            {
                race.Release();
            }
            Assert.Equal("Renamed through API", await slowRead);
            Assert.StartsWith("!", (string?)await cacheDb.StringGetAsync(key));
            Assert.Equal("Latest name", await ReadNameAsync());

            var membership = await db.StoreMemberships.SingleAsync(item => item.UserId == resources.Staff.Id, ct);
            membership.RevokedAt = CreatedAt.AddMinutes(1);
            await db.SaveChangesAsync(ct);
            using var revoked = await api.SendAsync(HttpMethod.Get, path, staffToken, ct);
            await AssertForbiddenAsync(revoked, ct);

            async Task<string> ReadNameAsync()
            {
                using var response = await api.SendAsync(HttpMethod.Get, path, staffToken, ct);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                return (await response.Content.ReadFromJsonAsync<StoreProductSummary>(ct))!.Name;
            }
        }, interceptor: race, configureServices: services => EnableCatalogCache(services, endpoint, cacheNamespace));
    }

    [Fact]
    public async Task CatalogReadsAndWritesFallBackWhenRedisIsUnavailable()
    {
        await using var redis = await StartCatalogRedisAsync();
        var endpoint = RedisEndpoint(redis);
        await redis.StopAsync();

        await RunAsync(async (db, api, ct) =>
        {
            var resources = await SeedStoreResourcesAsync(db, ct);
            var admin = User("cache-outage-admin", isAdmin: true);
            db.UserAccounts.Add(admin);
            await db.SaveChangesAsync(ct);
            var path = StoreProductPath(resources.North.Id, resources.Product.Id);
            var staffToken = api.Token(resources.Staff.IdentitySubject);

            using var first = await api.SendAsync(HttpMethod.Get, path, staffToken, ct);
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            Assert.Equal(resources.Product.Name, (await first.Content.ReadFromJsonAsync<StoreProductSummary>(ct))!.Name);

            using var patch = await api.SendAsync(HttpMethod.Patch, $"/api/v1/products/{resources.Product.Id}",
                api.Token(admin.IdentitySubject, mfa: true), ct, new { name = "Updated during Redis outage" });
            Assert.Equal(HttpStatusCode.OK, patch.StatusCode);
            using var after = await api.SendAsync(HttpMethod.Get, path, staffToken, ct);
            Assert.Equal(HttpStatusCode.OK, after.StatusCode);
            Assert.Equal("Updated during Redis outage", (await after.Content.ReadFromJsonAsync<StoreProductSummary>(ct))!.Name);
        }, configureServices: services => EnableCatalogCache(services, endpoint, Guid.NewGuid().ToString("N")));
    }

    private static async Task<IContainer> StartCatalogRedisAsync()
    {
        var redis = new ContainerBuilder("redis:8.12.0-alpine").WithPortBinding(6379, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(6379)).Build();
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await redis.StartAsync(deadline.Token);
            return redis;
        }
        catch
        {
            await redis.DisposeAsync();
            throw;
        }
    }

    private static string RedisEndpoint(IContainer redis) => $"{redis.Hostname}:{redis.GetMappedPublicPort(6379)}";

    private static string StoreProductPath(Guid storeId, Guid productId) => $"/api/v1/stores/{storeId}/products/{productId}";

    private static void EnableCatalogCache(IServiceCollection services, string endpoint, string cacheNamespace) =>
        services.PostConfigure<RedisOptions>(configuration =>
        {
            configuration.Enabled = true;
            configuration.ConnectionString = endpoint;
            configuration.CatalogNamespace = cacheNamespace;
        });

    private sealed class CatalogReadRace : DbCommandInterceptor
    {
        private readonly TaskCompletionSource readStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource releaseRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int armed;

        public Task ReadStarted => readStarted.Task;
        public void Arm() => Interlocked.Exchange(ref armed, 1);
        public void Release() => releaseRead.TrySetResult();

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM retailflow.products", StringComparison.Ordinal) &&
                Interlocked.Exchange(ref armed, 0) == 1)
            {
                readStarted.TrySetResult();
                await releaseRead.Task.WaitAsync(cancellationToken);
            }

            return result;
        }
    }
}
