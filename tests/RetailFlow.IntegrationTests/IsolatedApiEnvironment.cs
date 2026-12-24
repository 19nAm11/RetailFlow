using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RetailFlow.Infrastructure.Persistence;
using Testcontainers.PostgreSql;

namespace RetailFlow.IntegrationTests;

// Both runners use real loopback Kestrel, TLS-pinned Keycloak discovery, and a fresh migrated database.
internal sealed record IsolatedApiEnvironment(
    RetailFlowDbContext Database, HttpClient Identity, string Issuer, string Address, string Spki)
{
    public const string Realm = "retailflow-e2e";
    public const string Audience = "retailflow-api-e2e";

    public static async Task<int> RunAsync(byte[] realm, Func<IsolatedApiEnvironment, Task<int>> run,
        PostgresLoadDiagnostics? diagnostics = null, Action<IServiceCollection>? configureServices = null)
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("RETAILFLOW_TEST_POSTGRES")) ||
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("RETAILFLOW_TEST_RABBITMQ")))
        {
            throw new InvalidOperationException("The test host requires disposable containers. Clear external test service overrides.");
        }

        using var startup = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = startup.Token;
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        var now = DateTimeOffset.UtcNow;
        using var cert = request.CreateSelfSigned(now.AddMinutes(-5), now.AddHours(1));
        var spki = Convert.ToBase64String(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));

        var builder = new PostgreSqlBuilder(TestImages.Postgres)
            .WithDatabase("retailflow_e2e")
            .WithPassword(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)))
            .WithCreateParameterModifier(p => p.HostConfig!.PortBindings!["5432/tcp"][0].HostIP = "127.0.0.1");
        if (diagnostics != null)
        {
            builder = builder.WithCommand("-c", "shared_preload_libraries=pg_stat_statements",
                "-c", "pg_stat_statements.track=all", "-c", "pg_stat_statements.track_planning=on", "-c", "track_io_timing=on");
        }
        await using var postgres = builder.Build();
        await using var provider = new ContainerBuilder(TestImages.Keycloak)
            .WithResourceMapping(realm, FilePath.Of("/opt/keycloak/data/import/retailflow-e2e-realm.json"), 1000, 0, UnixFileModes.UserRead)
            .WithResourceMapping(Encoding.UTF8.GetBytes(cert.ExportCertificatePem()), FilePath.Of("/tmp/test.crt"), 1000, 0, UnixFileModes.UserRead)
            .WithResourceMapping(Encoding.UTF8.GetBytes(key.ExportPkcs8PrivateKeyPem()), FilePath.Of("/tmp/test.key"), 1000, 0, UnixFileModes.UserRead)
            .WithCommand("start-dev", "--import-realm", "--http-enabled=false", "--https-certificate-file=/tmp/test.crt",
                "--https-certificate-key-file=/tmp/test.key")
            .WithPortBinding(8443, assignRandomHostPort: true)
            .WithCreateParameterModifier(p => p.HostConfig!.PortBindings!["8443/tcp"][0].HostIP = "127.0.0.1")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(8443))
            .Build();
        await Task.WhenAll(postgres.StartAsync(ct), provider.StartAsync(ct));
        if (postgres.Hostname is not ("127.0.0.1" or "localhost") || provider.Hostname is not ("127.0.0.1" or "localhost"))
        {
            throw new InvalidOperationException("The test fixture requires local Docker.");
        }

        var issuer = $"https://127.0.0.1:{provider.GetMappedPublicPort(8443)}/realms/{Realm}";
        var options = new DbContextOptionsBuilder<RetailFlowDbContext>();
        options.UseRetailFlowPostgres(postgres.GetConnectionString());
        await using var db = new RetailFlowDbContext(options.Options);
        await db.Database.MigrateAsync(ct);

        // Pin only this provider's ephemeral certificate. JWT issuer, audience, signature and access checks stay enabled.
        using var transport = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ServerCertificateCustomValidationCallback = (message, peer, _, errors) =>
                message.RequestUri?.Authority == new Uri(issuer).Authority && cert.Equals(peer) &&
                errors is SslPolicyErrors.None or SslPolicyErrors.RemoteCertificateChainErrors
        };
        using var discovery = new HttpClient(transport, disposeHandler: false);
        using var metadata = JsonDocument.Parse(await discovery.GetStringAsync($"{issuer}/.well-known/openid-configuration", ct));
        if (metadata.RootElement.GetProperty("issuer").GetString() != issuer)
        {
            throw new InvalidOperationException("Unexpected test issuer.");
        }

        await using var api = new PostgreSqlApiFactory(db, issuer, Audience, null, adminAcr: "2",
            configureServices: services =>
            {
                diagnostics?.Configure(services);
                configureServices?.Invoke(services);
            },
            allowLoopbackReadiness: true, discoveryTransport: transport);
        api.UseDevelopmentLoopback();
        api.StartServer();
        var address = api.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return await run(new IsolatedApiEnvironment(db, discovery, issuer, address, spki));
    }
}
