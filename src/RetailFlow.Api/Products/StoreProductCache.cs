using RetailFlow.Infrastructure.Observability;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Options;
using RetailFlow.Application.Catalog;
using RetailFlow.Domain.Catalog;
using RetailFlow.Infrastructure.Configuration;
using StackExchange.Redis;

namespace RetailFlow.Api.Products;

/// <summary>Caches the global product summary for callers who have already been authorized for a store.</summary>
internal sealed class StoreProductCache(IOptions<RedisOptions> options, ILogger<StoreProductCache> logger) : IAsyncDisposable
{
    private const int SchemaVersion = 1;
    private const int MaxPayloadBytes = 4096;
    private static readonly TimeSpan OperationBudget = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan InvalidationLifetime = TimeSpan.FromMinutes(2);
    private const string FillIfUnchanged = """
        local current = redis.call('GET', KEYS[1]) or ''
        if current ~= ARGV[1] then return 0 end
        redis.call('SET', KEYS[1], ARGV[2], 'PX', ARGV[3])
        return 1
        """;

    private readonly RedisOptions settings = options.Value;
    private readonly Lazy<Task<ConnectionMultiplexer>> connection = new(() => ConnectAsync(options.Value.ConnectionString));

    public async Task<StoreProductSummary?> GetAsync(Guid productId, IProductCatalog catalog, CancellationToken ct)
    {
        if (!settings.Enabled)
        {
            return await catalog.GetStoreProductAsync(productId, ct);
        }

        var key = Key(productId);
        var (readSucceeded, observed) = await TryRedisAsync("read", db => db.StringGetAsync(key), ct);
        var payload = readSucceeded ? (byte[]?)observed : null;
        if (ReadProduct(payload, productId) is { } hit)
        {
            return hit;
        }

        var started = Stopwatch.GetTimestamp();
        var product = await catalog.GetStoreProductAsync(productId, ct);
        if (product is not null && readSucceeded && (payload is null || payload.Length <= MaxPayloadBytes))
        {
            var value = JsonSerializer.SerializeToUtf8Bytes(new CachedProduct(SchemaVersion, product.Id, product.Sku, product.Name),
                JsonSerializerOptions.Web);
            var ttl = Random.Shared.Next(45_000, 60_001) - (long)Math.Ceiling(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            if (ttl > 0 && value.Length <= MaxPayloadBytes)
            {
                await TryRedisAsync("fill", db => db.ScriptEvaluateAsync(FillIfUnchanged, [key],
                    [observed.IsNull ? RedisValue.EmptyString : observed, value, ttl]), ct);
            }
        }

        return product;
    }

    public async Task InvalidateAsync(Guid productId)
    {
        if (settings.Enabled)
        {
            // A unique marker prevents a fill that read the previous state from replacing this invalidation.
            await TryRedisAsync("invalidate", db => db.StringSetAsync(Key(productId), $"!{Guid.NewGuid():N}",
                InvalidationLifetime), CancellationToken.None);
        }
    }

    private RedisKey Key(Guid id) => $"retailflow:{settings.CatalogNamespace}:catalog:v{SchemaVersion}:{{product:{id:D}}}:summary";

    private static StoreProductSummary? ReadProduct(byte[]? payload, Guid id)
    {
        if (payload is not { Length: > 0 and <= MaxPayloadBytes } || payload[0] != (byte)'{')
        {
            return null;
        }

        try
        {
            var item = JsonSerializer.Deserialize<CachedProduct>(payload, JsonSerializerOptions.Web);
            return item is { SchemaVersion: SchemaVersion } && item.Id == id &&
                item.Sku is { Length: <= Product.MaxSkuLength } && !string.IsNullOrWhiteSpace(item.Sku) &&
                item.Name is { Length: <= Product.MaxNameLength } && !string.IsNullOrWhiteSpace(item.Name)
                ? new StoreProductSummary(item.Id, item.Sku, item.Name)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<(bool Succeeded, T Value)> TryRedisAsync<T>(string operation, Func<IDatabase, Task<T>> execute, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(OperationBudget);
        try
        {
            var client = await connection.Value.WaitAsync(deadline.Token);
            if (client.IsConnected)
            {
                return (true, await execute(client.GetDatabase()).WaitAsync(deadline.Token));
            }
        }
        catch (Exception error) when (IsCacheFailure(error) || error is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogDebug((int)LogCode.CacheOperationFailed, "Catalog cache {CacheOperation} failed with {FailureType}", operation, OperationalLogging.Classify(error));
        }

        ct.ThrowIfCancellationRequested();
        return (false, default!);
    }

    private static Task<ConnectionMultiplexer> ConnectAsync(string connectionString)
    {
        var config = ConfigurationOptions.Parse(connectionString);
        config.AbortOnConnectFail = false;
        config.BacklogPolicy = BacklogPolicy.FailFast;
        config.ConnectTimeout = 500;
        config.ConnectRetry = 1;
        return ConnectionMultiplexer.ConnectAsync(config);
    }

    private static bool IsCacheFailure(Exception error) => error is RedisException or TimeoutException or ArgumentException or IOException or SocketException;

    public async ValueTask DisposeAsync()
    {
        if (!connection.IsValueCreated)
        {
            return;
        }

        try
        {
            (await connection.Value).Dispose();
        }
        catch (Exception error) when (IsCacheFailure(error))
        {
            logger.LogDebug((int)LogCode.CacheCloseFailed, "Catalog cache closed after {FailureType}", OperationalLogging.Classify(error));
        }
    }

    private sealed record CachedProduct(int SchemaVersion, Guid Id, string Sku, string Name);
}
