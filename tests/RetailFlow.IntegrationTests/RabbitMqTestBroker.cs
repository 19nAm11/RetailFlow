using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using RetailFlow.Infrastructure.Messaging;

namespace RetailFlow.IntegrationTests;

internal sealed class RabbitMqTestBroker : IAsyncDisposable
{
    private const int AmqpPort = 5672;
    private IContainer? broker;

    public Uri ConnectionUri { get; private set; } = null!;

    public async Task StartAsync()
    {
        if (Environment.GetEnvironmentVariable("RETAILFLOW_TEST_RABBITMQ") is { Length: > 0 } external)
        {
            ConnectionUri = new Uri(external);
            if (!Uri.UnescapeDataString(ConnectionUri.AbsolutePath.TrimStart('/')).StartsWith("retailflow_test_", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Use an empty, disposable RabbitMQ virtual host named retailflow_test_*.");
            }

            await RabbitMqTopology.DeclareAsync(ConnectionUri.AbsoluteUri, CancellationToken.None);
            return;
        }

        const string user = "retailflow_tests";
        var password = Guid.NewGuid().ToString("N");
        var virtualHost = $"retailflow_test_{Guid.NewGuid():N}";
        broker = new ContainerBuilder(TestImages.RabbitMq)
            .WithEnvironment("RABBITMQ_DEFAULT_USER", user)
            .WithEnvironment("RABBITMQ_DEFAULT_PASS", password)
            .WithEnvironment("RABBITMQ_DEFAULT_VHOST", virtualHost)
            .WithPortBinding(AmqpPort, assignRandomHostPort: true)
            .WithCreateParameterModifier(p => p.HostConfig!.PortBindings!["5672/tcp"][0].HostIP = "127.0.0.1")
            // A CLI probe running as root can create the Erlang cookie before the broker starts as rabbitmq.
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(AmqpPort))
            .Build();
        using var startup = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await broker.StartAsync(startup.Token);
        ConnectionUri = new UriBuilder("amqp", broker.Hostname, broker.GetMappedPublicPort(AmqpPort), virtualHost)
        {
            UserName = user,
            Password = password
        }.Uri;

        // Docker's internal TCP probe can pass while the forwarded connection still closes before AMQP start.
        // Check the exact endpoint used by the tests. Never retry a scenario or an external broker.
        var probe = new ConnectionFactory { Uri = ConnectionUri, AutomaticRecoveryEnabled = false };
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var connection = await probe.CreateConnectionAsync(startup.Token);
                await RabbitMqTopology.DeclareAsync(ConnectionUri.AbsoluteUri, startup.Token);
                return;
            }
            catch (BrokerUnreachableException error) when (attempt < 5 && error.InnerException is IOException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), startup.Token);
            }
        }
    }

    public ValueTask DisposeAsync() => broker?.DisposeAsync() ?? ValueTask.CompletedTask;

    public async Task<Uri> CreateRestrictedAccountAsync(string profile, CancellationToken ct)
    {
        if (broker is null)
        {
            throw new InvalidOperationException("Account provisioning tests require an owned RabbitMQ container.");
        }

        using var stream = typeof(RabbitMqTestBroker).Assembly.GetManifestResourceStream("broker-permissions.json")!;
        using var policy = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var permissions = policy.RootElement.GetProperty(profile);
        var username = $"restricted_{profile}";
        var password = Guid.NewGuid().ToString("N");
        var vhost = Uri.UnescapeDataString(ConnectionUri.AbsolutePath.TrimStart('/'));
        const string passwordFile = "/tmp/retailflow-test-account-password";
        await broker.CopyAsync(Encoding.UTF8.GetBytes(password + "\n"), passwordFile, 0, 0, UnixFileModes.UserRead, ct);
        var provisioned = await broker.ExecAsync(["/bin/sh", "-ec",
            "IFS= read -r password < \"$1\"; rm -f \"$1\"; exec gosu rabbitmq rabbitmqctl -q add_user \"$2\" \"$password\"",
            "sh", passwordFile, username], ct);
        if (provisioned.ExitCode != 0)
        {
            throw new InvalidOperationException("Restricted RabbitMQ account creation failed.");
        }
        await RunAdminAsync(["set_permissions", "-p", vhost, username,
            permissions.GetProperty("configure").GetString()!,
            permissions.GetProperty("write").GetString()!,
            permissions.GetProperty("read").GetString()!]);
        return new UriBuilder(ConnectionUri) { UserName = username, Password = password }.Uri;

        async Task RunAdminAsync(string[] arguments)
        {
            var result = await broker.ExecAsync(["gosu", "rabbitmq", "rabbitmqctl", "-q", .. arguments], ct);
            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException("Restricted RabbitMQ account provisioning failed.");
            }
        }
    }

    public async Task SetApplicationRunningAsync(bool running, CancellationToken cancellationToken)
    {
        var command = running ? "start_app" : "stop_app";
        if (broker is not null)
        {
            var result = await broker.ExecAsync(["gosu", "rabbitmq", "rabbitmqctl", "-q", "-t", "20", command], cancellationToken);
            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException($"RabbitMQ {command} failed with exit code {result.ExitCode}.");
            }

            return;
        }

        var control = Environment.GetEnvironmentVariable("RETAILFLOW_TEST_RABBITMQ_CTL");
        var vhost = Uri.UnescapeDataString(ConnectionUri.AbsolutePath.TrimStart('/'));
        const string prefix = "retailflow_test_";
        if (!OperatingSystem.IsWindows() || !ConnectionUri.IsLoopback || control is null || !Path.IsPathFullyQualified(control) ||
            !Path.GetFileName(control).Equals("rabbitmqctl.bat", StringComparison.OrdinalIgnoreCase) || !File.Exists(control) ||
            !vhost.StartsWith(prefix, StringComparison.Ordinal) || vhost.Length <= prefix.Length ||
            !vhost[prefix.Length..].All(char.IsAsciiHexDigit))
        {
            throw new InvalidOperationException("For native tests, supply a disposable loopback RabbitMQ node named after its test virtual host and a full RETAILFLOW_TEST_RABBITMQ_CTL path.");
        }

        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command",
                     $"& $env:RETAILFLOW_TEST_RABBITMQ_CTL -n $env:RETAILFLOW_TEST_RABBITMQ_NODE -q -t 20 {command}; exit $LASTEXITCODE" })
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["RETAILFLOW_TEST_RABBITMQ_NODE"] = $"{vhost}@localhost";
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start RabbitMQ test control.");
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        await Task.WhenAll(process.WaitForExitAsync(cancellationToken), stdout, stderr);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"RabbitMQ {command} failed with exit code {process.ExitCode}.");
        }
    }
}
