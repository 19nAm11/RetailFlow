using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using RetailFlow.Application.Events;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Messaging;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Worker;

namespace RetailFlow.IntegrationTests;

public sealed partial class AccessPolicyTests
{
    private const string FaultMode = "--isolated-fault-child";
    private const string Listening = "fault-api-listening ";
    private const string Paused = "fault-checkpoint";

    private sealed record FaultSettings(string Database, string? PublicKey = null, bool AfterCommit = false, Uri? Broker = null);

    // VSTest loads the assembly directly. Subprocesses use explicit test-only modes.
    private static async Task<int> Main(string[] args)
    {
        if (args is ["--k6", var profile, var binary, var root, var outputDirectory, var minutes, .. var flags])
        {
            return await K6Environment.RunAsync(profile, binary, root, outputDirectory, int.Parse(minutes),
                flags.SingleOrDefault() ?? "default");
        }

        if (args is ["--playwright"])
        {
            return await PlaywrightEnvironment.RunAsync();
        }

        if (args is not [FaultMode])
        {
            return 0;
        }

        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = lifetime.Token;
        var input = await Console.In.ReadLineAsync(ct);
        var settings = JsonSerializer.Deserialize<FaultSettings>(input!)!;
        var connection = new NpgsqlConnectionStringBuilder(settings.Database);
        const string prefix = "retailflow_test_";
        if (connection.Database is not { } name || !name.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(name[prefix.Length..], "N", out _) || !IsLocal(connection.Host) ||
            (settings.Broker is { } target && (!target.IsLoopback || !target.AbsolutePath.StartsWith("/retailflow_test_", StringComparison.Ordinal))))
        {
            return 2;
        }

        if (settings.Broker is { } broker)
        {
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:ConnectionString"] = settings.Database,
                ["Messaging:ConnectionUri"] = broker.AbsoluteUri
            });
            builder.Services.AddRetailFlowWorkerOptions(builder.Configuration);
            builder.Services.AddRetailFlowPersistence();
            MessagingMetrics.AddTo(builder.Services);
            builder.Services.AddScoped<RabbitMqOutboxPublisher>();
            builder.Services.AddScoped<IOutboxPublisher, PauseConfirmedPublisher>();
            builder.Services.AddHostedService<OutboxWorker>();
            using var worker = builder.Build();
            await worker.StartAsync(ct);
            await Console.In.ReadLineAsync(ct);
            await worker.StopAsync(ct);
            return 0;
        }

        using var rsa = RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(settings.PublicKey!), out _);
        var gate = new DisconnectGate();
        IInterceptor checkpoint = settings.AfterCommit ? new PauseAfterCommit(gate) : new PauseBeforeClaimCompletion(gate);
        var options = new DbContextOptionsBuilder<RetailFlowDbContext>();
        options.UseRetailFlowPostgres(settings.Database);
        await using var db = new RetailFlowDbContext(options.Options);
        await using var host = new PostgreSqlApiFactory(db, Issuer, Audience, new RsaSecurityKey(rsa) { KeyId = KeyId }, AdminAcr,
            configureServices: services => services.ConfigureDbContext<RetailFlowDbContext>(o => o.AddInterceptors(checkpoint)));
        using var client = StartLoopbackClient(host);
        Console.WriteLine(Listening + client.BaseAddress);
        await gate.Reached.Task.WaitAsync(ct);
        Console.WriteLine(Paused);
        await Console.In.ReadLineAsync(ct);
        return 0;

        static bool IsLocal(string? hostName) => hostName == "localhost" ||
            (System.Net.IPAddress.TryParse(hostName, out var address) && System.Net.IPAddress.IsLoopback(address));
    }

    private sealed class PauseConfirmedPublisher(RabbitMqOutboxPublisher inner) : IOutboxPublisher
    {
        public async Task<OutboxPublishOutcome> PublishConfirmedAsync(IntegrationEventEnvelope message, CancellationToken ct)
        {
            var outcome = await inner.PublishConfirmedAsync(message, ct);
            if (outcome == OutboxPublishOutcome.Confirmed)
            {
                Console.WriteLine(Paused);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            return outcome;
        }
    }

    private sealed class FaultChild : IAsyncDisposable
    {
        private readonly Process child;
        private readonly TaskCompletionSource<Uri> listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource paused = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<Uri> Address => listening.Task;
        public Task Checkpoint => paused.Task;

        public FaultChild(FaultSettings settings)
        {
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add(typeof(FaultChild).Assembly.Location);
            start.ArgumentList.Add(FaultMode);
            start.Environment.Clear();
            foreach (var key in new[] { "PATH", "SystemRoot", "TEMP", "TMP", "HOME", "USERPROFILE", "DOTNET_ROOT" })
            {
                start.Environment[key] = Environment.GetEnvironmentVariable(key);
            }

            child = new Process { StartInfo = start };
            child.OutputDataReceived += (_, e) =>
            {
                if (e.Data == Paused)
                {
                    paused.TrySetResult();
                }
                else if (e.Data?.StartsWith(Listening, StringComparison.Ordinal) == true &&
                    Uri.TryCreate(e.Data[Listening.Length..], UriKind.Absolute, out var address) && address.IsLoopback)
                {
                    listening.TrySetResult(address);
                }
                else if (e.Data is null)
                {
                    var failure = new InvalidOperationException("Fault child exited before the expected checkpoint.");
                    listening.TrySetException(failure);
                    paused.TrySetException(failure);
                }
            };

            try
            {
                child.Start();
                child.BeginOutputReadLine();
                child.BeginErrorReadLine();
                // Transient test credentials stay out of command arguments and logs.
                child.StandardInput.WriteLine(JsonSerializer.Serialize(settings));
            }
            catch
            {
                child.Dispose();
                throw;
            }
        }

        public async Task TerminateAsync()
        {
            child.Kill();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async ValueTask DisposeAsync()
        {
            using (child)
            {
                if (!child.HasExited)
                {
                    await TerminateAsync();
                }
            }
        }
    }
}
