using System.Diagnostics;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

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

            return;
        }

        const string user = "retailflow_tests";
        var password = Guid.NewGuid().ToString("N");
        var virtualHost = $"retailflow_test_{Guid.NewGuid():N}";
        broker = new ContainerBuilder("rabbitmq:4.4.1-management")
            .WithEnvironment("RABBITMQ_DEFAULT_USER", user)
            .WithEnvironment("RABBITMQ_DEFAULT_PASS", password)
            .WithEnvironment("RABBITMQ_DEFAULT_VHOST", virtualHost)
            .WithPortBinding(AmqpPort, assignRandomHostPort: true)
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
    }

    public ValueTask DisposeAsync() => broker?.DisposeAsync() ?? ValueTask.CompletedTask;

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
