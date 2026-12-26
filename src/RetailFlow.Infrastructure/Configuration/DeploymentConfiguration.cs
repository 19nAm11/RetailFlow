using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace RetailFlow.Infrastructure.Configuration;

public readonly record struct DeploymentConfiguration(string? Profile, string? PostgresHost)
{
    public bool IsHosted => Profile is not null;

    public static DeploymentConfiguration Read(IConfiguration configuration, IHostEnvironment environment, bool requiresDatabase = true)
    {
        var profile = configuration["Deployment:Profile"];
        var onAzure = !string.IsNullOrWhiteSpace(configuration["CONTAINER_APP_NAME"]) ||
            !string.IsNullOrWhiteSpace(configuration["CONTAINER_APP_JOB_NAME"]);
        if (string.IsNullOrEmpty(profile) && !onAzure)
        {
            return default;
        }

        if (profile is not ("staging" or "demo") || !environment.IsProduction())
        {
            throw Invalid("Deployment:Profile must be staging or demo with the Production host environment.");
        }

        var postgresHost = configuration["Deployment:PostgresHost"];
        if (requiresDatabase && (postgresHost is null || Uri.CheckHostName(postgresHost) != UriHostNameType.Dns ||
            !postgresHost.EndsWith(".postgres.database.azure.com", StringComparison.OrdinalIgnoreCase)))
        {
            throw Invalid("Deployment:PostgresHost must be the provisioned Azure PostgreSQL FQDN.");
        }

        return new DeploymentConfiguration(profile, postgresHost);
    }

    private static OptionsValidationException Invalid(string message) =>
        new(Options.DefaultName, typeof(DeploymentConfiguration), [message]);
}
