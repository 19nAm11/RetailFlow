using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using RetailFlow.Infrastructure.Persistence;

namespace RetailFlow.IntegrationTests;

internal sealed class PostgreSqlApiFactory(
    RetailFlowDbContext db,
    string issuer,
    string audience,
    RsaSecurityKey? signingKey,
    string? adminAcr,
    string? mfaTimestampClaim = null,
    string? invitationClientId = null,
    Action<IServiceCollection>? configureServices = null,
    bool allowLoopbackReadiness = false,
    HttpMessageHandler? discoveryTransport = null) : HttpsApiFactory
{
    private bool loopback;

    public void UseDevelopmentLoopback()
    {
        loopback = true;
        UseKestrel(options => options.Listen(System.Net.IPAddress.Loopback, 0));
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(loopback ? Environments.Development : Environments.Production);
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            // Do not inherit a developer's database, Redis or identity provider settings.
            configuration.Sources.Clear();
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:ConnectionString"] = db.Database.GetConnectionString(),
                ["Authentication:Authority"] = issuer,
                ["Authentication:Audience"] = audience,
                ["Authentication:AdminMfaAcr"] = adminAcr,
                ["Authentication:AdminMfaTimestampClaim"] = mfaTimestampClaim,
                ["Authentication:InvitationClientId"] = invitationClientId
            });
            if (allowLoopbackReadiness)
            {
                configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Readiness:AllowedNetworks:0"] = "127.0.0.1/32" });
            }
        });
        builder.ConfigureTestServices(services =>
        {
            services.AddDataProtection().UseEphemeralDataProtectionProvider();
            // Replace discovery transport only. The API validates signatures and resolves grants normally.
            services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, bearer =>
                bearer.BackchannelHttpHandler = discoveryTransport ?? new OidcTestBackchannel(issuer, issuer,
                    (signingKey ?? throw new InvalidOperationException("Missing test discovery key.")).KeyId,
                    signingKey.Rsa.ExportParameters(false)));
            configureServices?.Invoke(services);
        });
    }
}
