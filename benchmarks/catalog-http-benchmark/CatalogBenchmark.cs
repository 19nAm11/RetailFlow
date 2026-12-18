using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Infrastructure.Persistence.Entities;
using RetailFlow.IntegrationTests;

internal static class CatalogBenchmark
{
    private const int CatalogSize = 50_000;
    private const int HotKeys = 96;
    private static readonly int Requests = int.TryParse(Environment.GetEnvironmentVariable("CATALOG_BENCH_REQUESTS"), out var count)
        && count is >= 100 and <= 49_000 && count % 10 == 0 ? count : 24_000;
    private const int Workers = 12;
    private const string Issuer = "https://benchmark.invalid";
    private const string Audience = "retailflow-benchmark";
    private const string Subject = "catalog-benchmark-viewer";
    private const string KeyId = "catalog-benchmark";
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    public static async Task Main()
    {
        var output = Env("CATALOG_BENCH_OUTPUT");
        Directory.CreateDirectory(output);
        var dbConnection = Env("CATALOG_BENCH_POSTGRES");
        var redisEndpoint = Env("CATALOG_BENCH_REDIS");
        var postgresContainer = Env("CATALOG_BENCH_POSTGRES_CONTAINER");
        var redisContainer = Env("CATALOG_BENCH_REDIS_CONTAINER");
        var root = Directory.GetCurrentDirectory();
        using var signingKey = RSA.Create(2048);
        var jwt = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer, Audience = Audience, Claims = new Dictionary<string, object> { ["sub"] = Subject },
            Expires = DateTime.UtcNow.AddHours(2), SigningCredentials = new SigningCredentials(
                new RsaSecurityKey(signingKey) { KeyId = KeyId }, SecurityAlgorithms.RsaSha256)
        });

        var stores = await SeedAsync(dbConnection);
        var productIds = Enumerable.Range(1, Requests + HotKeys).Select(number =>
            Guid.Parse(Convert.ToHexString(MD5.HashData(Encoding.ASCII.GetBytes(number.ToString(CultureInfo.InvariantCulture)))))).ToArray();
        await SaveJson("settings.json", new { CatalogSize, Stores = stores.Length, HotKeys, Requests, Workers,
            LoopbackHttp = true, InProcessLoadGenerator = true, StartedUtc = DateTimeOffset.UtcNow, LogicalProcessors = Environment.ProcessorCount,
            Runtime = Environment.Version.ToString(), Os = Environment.OSVersion.ToString(),
            schedule = new[] { "hot-off-1", "hot-on-1", "wide-on-1", "wide-off-1", "wide-off-2", "wide-on-2", "hot-on-2", "hot-off-2" } });

        foreach (var (workload, enabled, repetition) in new[] { ("hot", false, 1), ("hot", true, 1), ("wide", true, 1),
            ("wide", false, 1), ("wide", false, 2), ("wide", true, 2), ("hot", true, 2), ("hot", false, 2) })
        {
            var phase = $"{workload}-{(enabled ? "on" : "off")}-{repetition}";
            var counter = new SqlCounter();
            using var factory = new CatalogHost(root, dbConnection, redisEndpoint, enabled, signingKey.ExportParameters(false), counter);
            factory.UseKestrel(0);
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
            client.Timeout = TimeSpan.FromSeconds(15);

            foreach (var (id, index) in productIds.Take(HotKeys).Select((id, index) => (id, index)))
            {
                using var preload = await client.GetAsync(Detail(id, index));
                preload.EnsureSuccessStatusCode();
            }
            for (var index = 0; index < 120; index++)
            {
                using var warm = await client.GetAsync(index % 10 == 0 ? List(index) : Detail(productIds[index % HotKeys], index));
                warm.EnsureSuccessStatusCode();
            }

            var before = await SnapshotAsync();
            using var process = Process.GetCurrentProcess();
            counter.Reset();
            var samples = new Sample[Requests];
            process.Refresh();
            var cpuStart = process.TotalProcessorTime.TotalMilliseconds;
            var processMemoryBefore = process.WorkingSet64;
            var startedUtc = DateTimeOffset.UtcNow;
            var watch = Stopwatch.StartNew();
            await Task.WhenAll(Enumerable.Range(0, Workers).Select(worker => SendAsync(worker)));
            watch.Stop();
            var finishedUtc = DateTimeOffset.UtcNow;
            process.Refresh();
            var processCpuMs = process.TotalProcessorTime.TotalMilliseconds - cpuStart;
            var processMemoryAfter = process.WorkingSet64;
            var after = await SnapshotAsync();

            await using (var file = File.CreateText(Path.Combine(output, $"{phase}-requests.jsonl")))
            {
                foreach (var sample in samples)
                {
                    await file.WriteLineAsync(JsonSerializer.Serialize(sample, Json));
                }
            }

            var detailRequests = samples.Count(row => row.Route == "detail");
            var detailsSql = counter.DetailReads;
            var errors = samples.Count(sample => sample.Status != 200);
            var result = new
            {
                phase, workload, enabled, repetition, startedUtc, finishedUtc, requests = samples.Length, detailRequests,
                detailsSql, listSql = counter.ListReads, authSql = counter.Authorizations, errors,
                effectiveDetailHits = enabled && errors == 0 ? detailRequests - detailsSql : (int?)null,
                elapsedSeconds = watch.Elapsed.TotalSeconds, requestsPerSecond = samples.Length / watch.Elapsed.TotalSeconds,
                overall = Percentiles(samples), detail = Percentiles(samples.Where(row => row.Route == "detail")),
                list = Percentiles(samples.Where(row => row.Route == "list")), processCpuMs, processMemoryBefore, processMemoryAfter,
                before, after
            };
            await SaveJson($"{phase}-summary.json", result);
            Console.WriteLine($"{phase} finished with {samples.Length} requests, {errors} errors, {detailsSql} catalog detail reads, and {counter.Authorizations} authorization reads.");
            if (errors != 0 || !enabled && detailsSql != detailRequests || enabled && (detailsSql < 0 || detailsSql > detailRequests) ||
                counter.ListReads != Requests - detailRequests || counter.Authorizations != Requests)
            {
                throw new InvalidOperationException($"Request or SQL count validation failed in {phase}.");
            }

            async Task SendAsync(int worker)
            {
                for (var index = worker; index < Requests; index += Workers)
                {
                    var list = index % 10 == 0;
                    var hot = !list && (workload == "hot" ? index % 10 != 9 : index % 2 == 0);
                    var product = productIds[hot ? (index * 31) % HotKeys : HotKeys + index];
                    var start = watch.Elapsed.TotalMilliseconds;
                    try
                    {
                        using var response = await client.GetAsync(list ? List(index) : Detail(product, index));
                        var bytes = await response.Content.ReadAsByteArrayAsync();
                        samples[index] = new Sample(index, worker, list ? "list" : "detail", hot, stores[index % stores.Length],
                            list ? null : product, start, watch.Elapsed.TotalMilliseconds - start, (int)response.StatusCode, bytes.Length, null);
                    }
                    catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
                    {
                        samples[index] = new Sample(index, worker, list ? "list" : "detail", hot, stores[index % stores.Length],
                            list ? null : product, start, watch.Elapsed.TotalMilliseconds - start, 0, 0, error.GetType().Name);
                    }
                }
            }
        }

        string Detail(Guid product, int index) => $"/api/v1/stores/{stores[index % stores.Length]:D}/products/{product:D}";
        string List(int index) => $"/api/v1/stores/{stores[index % stores.Length]:D}/products";
        Task SaveJson<T>(string file, T value) => File.WriteAllTextAsync(Path.Combine(output, file), JsonSerializer.Serialize(value, Json));

        async Task<object> SnapshotAsync() => new
        {
            utc = DateTimeOffset.UtcNow,
            postgresCgroup = await DockerAsync("exec", postgresContainer, "cat", "/sys/fs/cgroup/cpu.stat", "/sys/fs/cgroup/memory.current"),
            redisCgroup = await DockerAsync("exec", redisContainer, "cat", "/sys/fs/cgroup/cpu.stat", "/sys/fs/cgroup/memory.current"),
            redisStats = await DockerAsync("exec", redisContainer, "redis-cli", "--raw", "INFO", "stats"),
            redisMemory = await DockerAsync("exec", redisContainer, "redis-cli", "--raw", "INFO", "memory")
        };
    }

    private static async Task<Guid[]> SeedAsync(string connection)
    {
        var options = new DbContextOptionsBuilder<RetailFlowDbContext>();
        options.UseRetailFlowPostgres(connection);
        await using var db = new RetailFlowDbContext(options.Options);
        await db.Database.MigrateAsync();
        var now = DateTime.UtcNow;
        var viewer = new UserAccount { Id = Guid.NewGuid(), IdentitySubject = Subject, IdentityIssuer = Issuer, CreatedAt = now };
        var stores = Enumerable.Range(1, 4).Select(number => new Store(Guid.NewGuid(), $"BENCH-{number}", $"Benchmark {number}",
            "Tampa", "FL", "US", now)).ToArray();
        db.Add(viewer);
        db.AddRange(stores);
        db.AddRange(stores.Select(store => new StoreMembership { UserId = viewer.Id, StoreId = store.Id, Role = "viewer", GrantedAt = now }));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO retailflow.products (id, sku, name, unit_price, currency, is_active, created_at, updated_at)
            SELECT md5(n::text)::uuid, 'SKU-' || lpad(n::text, 6, '0'), 'Catalog product ' || n, 10, 'USD', true, now(), now()
            FROM generate_series(1, {CatalogSize}) AS n
            """);
        await db.Database.ExecuteSqlRawAsync("ANALYZE retailflow.products");
        return stores.Select(store => store.Id).ToArray();
    }

    private static object Percentiles(IEnumerable<Sample> samples)
    {
        var values = samples.Select(sample => sample.DurationMs).Order().ToArray();
        return new { p50 = At(.50), p95 = At(.95), p99 = At(.99) };
        double At(double point) => values[(int)Math.Ceiling(point * values.Length) - 1];
    }

    private static string Env(string key) => Environment.GetEnvironmentVariable(key) ?? throw new InvalidOperationException(key);

    private static async Task<string> DockerAsync(params string[] arguments)
    {
        var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(await errors);
        }
        return (await output).Trim();
    }

    private sealed record Sample(int Index, int Worker, string Route, bool Hot, Guid Store, Guid? Product, double StartMs,
        double DurationMs, int Status, int Bytes, string? Error);

    private sealed class CatalogHost(string root, string db, string redis, bool enabled, RSAParameters publicKey, SqlCounter counter)
        : WebApplicationFactory<global::Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Production");
            builder.UseContentRoot(Path.Combine(root, "src", "RetailFlow.Api"));
            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                configuration.Sources.Clear();
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Database:ConnectionString"] = db, ["Authentication:Authority"] = Issuer, ["Authentication:Audience"] = Audience,
                    ["Redis:Enabled"] = enabled.ToString(), ["Redis:ConnectionString"] = redis,
                    ["Redis:CatalogNamespace"] = $"benchmark-{Guid.NewGuid():N}"
                });
            });
            builder.ConfigureLogging(logging => logging.ClearProviders());
            builder.ConfigureTestServices(services =>
            {
                services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, bearer =>
                    bearer.BackchannelHttpHandler = new OidcTestBackchannel(Issuer, Issuer, KeyId, publicKey));
                services.ConfigureDbContext<RetailFlowDbContext>(options => options.AddInterceptors(counter));
            });
        }
    }

    private sealed class SqlCounter : DbCommandInterceptor
    {
        private int details, lists, authorizations;
        public int DetailReads => details;
        public int ListReads => lists;
        public int Authorizations => authorizations;
        public void Reset() => (details, lists, authorizations) = (0, 0, 0);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            var sql = command.CommandText;
            if (sql.Contains("FROM retailflow.products", StringComparison.Ordinal))
            {
                if (sql.Contains("WHERE p.id =", StringComparison.Ordinal)) Interlocked.Increment(ref details);
                else Interlocked.Increment(ref lists);
            }
            if (sql.Contains("retailflow.users", StringComparison.Ordinal)) Interlocked.Increment(ref authorizations);
            return ValueTask.FromResult(result);
        }
    }
}
