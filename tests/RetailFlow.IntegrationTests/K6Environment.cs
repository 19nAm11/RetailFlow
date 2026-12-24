using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using RetailFlow.Api.Http;
using static RetailFlow.IntegrationTests.IsolatedApiEnvironment;

namespace RetailFlow.IntegrationTests;

internal static class K6Environment
{
    private const string Client = "retailflow-load";
    private const string Subject = "50000000-0000-4000-8000-000000000001";

    public static Task<int> RunAsync(string profile, string binary, string root, string output, int soakMinutes, string mode)
    {
        if (profile is not ("smoke" or "load" or "stress" or "soak" or "mixed" or "perf01") || soakMinutes is < 1 or > 45)
        {
            throw new ArgumentException("Unknown load profile.");
        }

        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var realm = JsonSerializer.SerializeToUtf8Bytes(new
        {
            realm = Realm,
            enabled = true,
            sslRequired = "all",
            accessTokenLifespan = profile == "soak" ? (soakMinutes + 3) * 60 : 1200,
            clients = new[]
            {
                new
                {
                    clientId = Client,
                    enabled = true,
                    secret,
                    serviceAccountsEnabled = true,
                    standardFlowEnabled = false,
                    directAccessGrantsEnabled = false,
                    protocolMappers = new[]
                    {
                        new
                        {
                            name = "API audience",
                            protocol = "openid-connect",
                            protocolMapper = "oidc-audience-mapper",
                            config = new Dictionary<string, string>
                            {
                                ["included.custom.audience"] = Audience,
                                ["access.token.claim"] = "true"
                            }
                        }
                    }
                }
            },
            users = new[] { new { id = Subject, username = $"service-account-{Client}", enabled = true, serviceAccountClientId = Client } }
        });
        var diagnostics = mode switch
        {
            "default" => null,
            "diagnostics" => new PostgresLoadDiagnostics(false),
            "prepared" => new PostgresLoadDiagnostics(true),
            _ => throw new ArgumentException("Unknown database mode.")
        };
        return IsolatedApiEnvironment.RunAsync(realm, async host =>
        {
            await SeedAsync(host, root);
            await ReconcileAsync(host, 0, Path.Combine(output, "seed-database.json"));
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = Client,
                ["client_secret"] = secret
            });
            using var tokenResponse = await host.Identity.PostAsync($"{host.Issuer}/protocol/openid-connect/token", form);
            tokenResponse.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await tokenResponse.Content.ReadAsStreamAsync());
            var token = json.RootElement.GetProperty("access_token").GetString()!;
            using var api = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
            var account = host.Address + "/api/v1/users/me";
            using var anonymous = await api.GetAsync(account);
            if (anonymous.StatusCode != HttpStatusCode.Unauthorized)
            {
                throw new InvalidOperationException("Anonymous preflight failed.");
            }

            api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var authorized = await api.GetAsync(account);
            authorized.EnsureSuccessStatusCode();
            var creates = 0;
            // Paced profiles start cold at one VU. Only the fixed-rate baselines need separate warm-up.
            var phases = profile is "mixed" or "perf01" ? new[] { "warmup", profile } : new[] { profile };
            foreach (var phase in phases)
            {
                Task<int> Run() => RunPhaseAsync(phase, binary, root, output, host.Address, token, soakMinutes);
                var exitCode = diagnostics != null && phase == profile
                    ? await diagnostics.MeasureAsync(host.Database.Database.GetConnectionString()!, output, Run)
                    : await Run();
                var file = Path.Combine(output, phase + ".json");
                if (!File.Exists(file))
                {
                    throw new InvalidOperationException($"Missing k6 report for {phase} (exit {exitCode}).");
                }

                using var report = JsonDocument.Parse(await File.ReadAllBytesAsync(file));
                creates += report.RootElement.GetProperty("created").GetInt32();
                await ReconcileAsync(host, creates, Path.Combine(output, phase + "-database.json"));
                if (exitCode != 0)
                {
                    return exitCode;
                }
                var summary = report.RootElement;
                var issued = summary.GetProperty("issued").GetInt32();
                if (issued == 0 || issued != summary.GetProperty("completed").GetInt32() ||
                    issued != summary.GetProperty("httpRequests").GetInt32() ||
                    summary.GetProperty("failed").GetArrayLength() != 0)
                {
                    throw new InvalidOperationException("Incomplete k6 run or failed thresholds.");
                }
            }
            return 0;
        }, diagnostics, services => services.Configure<ApiRateLimits>(limits =>
        {
            // This isolated capacity benchmark multiplexes all VUs through one identity and peer.
            limits.Peer = limits.Reads = limits.OrderCreation = 100000;
        }));
    }

    private static async Task SeedAsync(IsolatedApiEnvironment host, string root)
    {
        await using var connection = new NpgsqlConnection(host.Database.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var sql = await File.ReadAllTextAsync(Path.Combine(root, "tests", "load", "seed.sql"));
        await using var command = new NpgsqlCommand(sql, connection, transaction) { CommandTimeout = 120 };
        command.Parameters.AddWithValue("issuer", host.Issuer);
        command.Parameters.AddWithValue("subject", Subject);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
        var db = host.Database;
        if (await db.Stores.CountAsync() != 10 || await db.Products.CountAsync() != 1000 ||
            await db.Inventory.CountAsync() != 10000 || await db.Orders.CountAsync() != 10000)
        {
            throw new InvalidOperationException("Unexpected load fixture size.");
        }
    }

    private static async Task<int> RunPhaseAsync(string phase, string binary, string root, string output, string address, string token, int soakMinutes)
    {
        var start = new ProcessStartInfo(binary)
        {
            WorkingDirectory = output,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        // Neither cloud credentials, user k6 configuration nor proxy settings belong in this run.
        start.Environment.Clear();
        foreach (var key in new[] { "SystemRoot", "TEMP", "TMP", "TMPDIR", "PATH" })
        {
            start.Environment[key] = Environment.GetEnvironmentVariable(key);
        }
        start.Environment["HOME"] = output;
        start.Environment["USERPROFILE"] = output;
        start.Environment["APPDATA"] = output;
        start.Environment["RF_LOAD_API"] = address;
        start.Environment["RF_LOAD_TOKEN"] = token;
        start.Environment["RF_LOAD_PHASE"] = phase;
        start.Environment["RF_SOAK_MINUTES"] = soakMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture);
        start.Environment["RF_LOAD_RUN"] = Path.GetFileName(output);
        start.Environment["K6_NO_USAGE_REPORT"] = "true";
        foreach (var arg in new[] { "run", "--quiet", "--no-color", "--address=", "--out", $"json={phase}.ndjson.gz",
            Path.Combine(root, "tests", "load", "baseline.js") })
        {
            start.ArgumentList.Add(arg);
        }

        using var process = Process.Start(start)!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(phase == "soak" ? soakMinutes + 2 : 12));
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            return process.ExitCode;
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
        }
    }

    private static async Task ReconcileAsync(IsolatedApiEnvironment host, int creates, string file)
    {
        var db = host.Database;
        var pending = await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM retailflow.orders WHERE status = 'pending'
            """).SingleAsync();
        var mismatches = await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM retailflow.inventory i
            LEFT JOIN (
                SELECT li.store_id, li.product_id, sum(li.quantity) AS held
                FROM retailflow.order_items li JOIN retailflow.orders o ON o.id = li.order_id
                WHERE o.status = 'pending' GROUP BY li.store_id, li.product_id
            ) r USING (store_id, product_id)
            WHERE i.on_hand <> 1000 OR i.reserved <> coalesce(r.held,0) OR i.reserved NOT BETWEEN 0 AND i.on_hand
            """).SingleAsync();
        var orders = await db.Orders.CountAsync();
        var databaseBytes = await db.Database.SqlQuery<long>($"""
            SELECT pg_database_size(current_database()) AS "Value"
            """).SingleAsync();
        var stores = await db.Stores.CountAsync();
        var products = await db.Products.CountAsync();
        var balances = await db.Inventory.CountAsync();
        var keys = await db.IdempotencyRecords.CountAsync();
        var reservations = await db.StockReservations.CountAsync() - 10000;
        var movements = await db.InventoryMovements.CountAsync();
        var outbox = await db.OutboxEvents.CountAsync();
        var valid = orders == 10000 + creates && pending == creates && keys == creates && reservations == creates * 2 &&
            movements == creates * 2 && outbox == creates && mismatches == 0 && balances == 10000 && stores == 10 && products == 1000;
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(new
        {
            valid,
            databaseBytes,
            stores,
            products,
            balances,
            expectedNewOrders = creates,
            orders,
            pending,
            keys,
            reservations,
            movements,
            outbox,
            mismatches
        }));
        if (!valid)
        {
            throw new InvalidOperationException("PostgreSQL reconciliation failed. See " + file);
        }
    }
}
