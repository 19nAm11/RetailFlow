using System.Data.Common;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace RetailFlow.Infrastructure.Configuration;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddRetailFlowApiOptions(
        this IServiceCollection services,
        IConfiguration configuration,
        DeploymentConfiguration deployment = default)
    {
        AddSharedOptions(services, configuration, deployment, "retailflow_api");

        services.AddOptions<AuthenticationOptions>()
            .Bind(configuration.GetSection(AuthenticationOptions.SectionName))
            .Validate(options => IsValidAuthority(options.Authority),
                "Authentication:Authority must be an absolute HTTPS URL without credentials, a query, or a fragment.")
            .Validate(options => !deployment.IsHosted || IsHostedIssuer(options.Authority),
                "Authentication:Authority must use the hosted Auth0 HTTPS origin with its exact trailing slash.")
            .Validate(options => !string.IsNullOrEmpty(options.Audience) &&
                    options.Audience.All(character => !char.IsWhiteSpace(character) && !char.IsControl(character)),
                "Authentication:Audience is required and cannot contain whitespace or control characters.")
            .Validate(options => string.IsNullOrWhiteSpace(options.AdminMfaAcr) || string.IsNullOrWhiteSpace(options.AdminMfaTimestampClaim),
                "Configure only one of Authentication:AdminMfaAcr and Authentication:AdminMfaTimestampClaim.")
            .Validate(options => string.IsNullOrWhiteSpace(options.AdminMfaTimestampClaim) || IsValidAuthority(options.AdminMfaTimestampClaim),
                "Authentication:AdminMfaTimestampClaim must be an absolute HTTPS claim name.")
            .ValidateOnStart();

        return services;
    }

    public static IServiceCollection AddRetailFlowWorkerOptions(
        this IServiceCollection services,
        IConfiguration configuration,
        DeploymentConfiguration deployment = default,
        bool recoverEvent = false)
    {
        AddSharedOptions(services, configuration, deployment, recoverEvent ? "retailflow_recovery" : "retailflow_worker");

        services.AddOptions<MessagingOptions>()
            .Bind(configuration.GetSection(MessagingOptions.SectionName))
            .Validate(options => MessagingOptions.IsValidConnectionUri(options.ConnectionUri, deployment.IsHosted),
                MessagingOptions.ConnectionUriError(deployment.IsHosted))
            .Validate(options => options.ConsumerPrefetch is >= 1 and <= 100,
                "Messaging:ConsumerPrefetch must be between 1 and 100.")
            .ValidateOnStart();

        return services;
    }

    public static IServiceCollection AddRetailFlowMaintenanceOptions(
        this IServiceCollection services, IConfiguration configuration, DeploymentConfiguration deployment = default)
    {
        AddSharedOptions(services, configuration, deployment, "retailflow_rebuild");
        return services;
    }

    private static void AddSharedOptions(IServiceCollection services, IConfiguration configuration,
        DeploymentConfiguration deployment, string databaseUser)
    {
        services.AddOptions<DatabaseOptions>()
            .Bind(configuration.GetSection(DatabaseOptions.SectionName))
            .Validate(options => IsValidConnectionString(options.ConnectionString, deployment, databaseUser),
                deployment.IsHosted
                    ? $"Database:ConnectionString must use Deployment:PostgresHost, database retailflow, the {databaseUser} login and password, and SSL Mode=VerifyFull. Disable Log Parameters, Include Error Detail and Persist Security Info."
                    : "Database:ConnectionString requires Host, Database and a valid port. Disable Log Parameters, Include Error Detail and Persist Security Info.")
            .ValidateOnStart();

        services.AddOptions<RedisOptions>()
            .Bind(configuration.GetSection(RedisOptions.SectionName))
            .Validate(options => !options.Enabled || !string.IsNullOrWhiteSpace(options.ConnectionString),
                "Redis:ConnectionString is required when Redis:Enabled is true.")
            .ValidateOnStart();

        var operations = configuration.GetSection(OperationalOptions.SectionName);
        services.AddSingleton<IOptionsChangeTokenSource<OperationalOptions>>(
            new ConfigurationChangeTokenSource<OperationalOptions>(operations));
        services.AddOptions<OperationalOptions>()
            .Configure(options =>
            {
                options.ReservationLifetimeMinutes = ReadInteger(operations,
                    nameof(options.ReservationLifetimeMinutes), options.ReservationLifetimeMinutes);
                options.ExpiryPollIntervalSeconds = ReadInteger(operations,
                    nameof(options.ExpiryPollIntervalSeconds), options.ExpiryPollIntervalSeconds);
                options.ExpiryBatchSize = ReadInteger(operations,
                    nameof(options.ExpiryBatchSize), options.ExpiryBatchSize);
                options.OutboxBatchSize = ReadInteger(operations,
                    nameof(options.OutboxBatchSize), options.OutboxBatchSize);
                options.OutboxPollIntervalSeconds = ReadInteger(operations,
                    nameof(options.OutboxPollIntervalSeconds), options.OutboxPollIntervalSeconds);
                options.OutboxMaxAttempts = ReadInteger(operations,
                    nameof(options.OutboxMaxAttempts), options.OutboxMaxAttempts);
            })
            .Validate(options => options.ReservationLifetimeMinutes > 0,
                "Operations:ReservationLifetimeMinutes must be greater than zero.")
            .Validate(options => options.ExpiryPollIntervalSeconds is > 0 and < 60,
                "Operations:ExpiryPollIntervalSeconds must be between 1 and 59.")
            .Validate(options => options.ExpiryBatchSize is >= 1 and <= 500,
                "Operations:ExpiryBatchSize must be between 1 and 500.")
            .Validate(options => options.OutboxBatchSize is >= 1 and <= 100,
                "Operations:OutboxBatchSize must be between 1 and 100.")
            .Validate(options => options.OutboxPollIntervalSeconds is >= 1 and <= 60,
                "Operations:OutboxPollIntervalSeconds must be between 1 and 60.")
            .Validate(options => options.OutboxMaxAttempts is >= 1 and <= 50,
                "Operations:OutboxMaxAttempts must be between 1 and 50.")
            .ValidateOnStart();
    }

    private static int ReadInteger(IConfigurationSection section, string key, int defaultValue)
    {
        var value = section[key];
        if (value is null)
        {
            return defaultValue;
        }

        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
        {
            return number;
        }

        throw new OptionsValidationException(Options.DefaultName, typeof(OperationalOptions),
            [$"{section.Path}:{key} must be a whole number in the 32-bit integer range."]);
    }

    private static bool IsValidConnectionString(string connectionString, DeploymentConfiguration deployment, string databaseUser)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return false;
        }

        try
        {
            var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
            if (builder.TryGetValue("Port", out var port) &&
                (!int.TryParse(port?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var portNumber) ||
                    portNumber is < 1 or > 65535))
            {
                return false;
            }

            var settings = new NpgsqlConnectionStringBuilder(connectionString);
            return !settings.LogParameters && !settings.IncludeErrorDetail && !settings.PersistSecurityInfo &&
                builder.TryGetValue("Host", out var host) &&
                !string.IsNullOrWhiteSpace(host?.ToString()) &&
                builder.TryGetValue("Database", out var database) &&
                !string.IsNullOrWhiteSpace(database?.ToString()) &&
                (!deployment.IsHosted || deployment.PostgresHost is not null &&
                    string.Equals(settings.Host, deployment.PostgresHost, StringComparison.OrdinalIgnoreCase) &&
                    settings.Port == 5432 && settings.Database == "retailflow" && settings.Username == databaseUser &&
                    !string.IsNullOrEmpty(settings.Password) && settings.SslMode == SslMode.VerifyFull);
        }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException)
        {
            return false;
        }
    }

    private static bool IsValidAuthority(string authority) =>
        Uri.TryCreate(authority, UriKind.Absolute, out var uri) &&
        authority == authority.Trim() &&
        uri.Scheme == Uri.UriSchemeHttps &&
        uri.Host.Length > 0 &&
        uri.UserInfo.Length == 0 &&
        uri.Query.Length == 0 &&
        uri.Fragment.Length == 0;

    private static bool IsHostedIssuer(string authority) =>
        Uri.TryCreate(authority, UriKind.Absolute, out var uri) && uri.IsDefaultPort &&
        uri.AbsolutePath == "/" && authority.EndsWith('/') && uri.HostNameType == UriHostNameType.Dns &&
        !uri.IsLoopback && !uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) &&
        !uri.Host.EndsWith(".invalid", StringComparison.OrdinalIgnoreCase) &&
        !uri.Host.EndsWith(".test", StringComparison.OrdinalIgnoreCase);
}
