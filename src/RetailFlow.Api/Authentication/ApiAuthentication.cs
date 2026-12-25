using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using RetailFlow.Api.Health;
using RetailFlow.Infrastructure.Configuration;

namespace RetailFlow.Api.Authentication;

internal static class ApiAuthentication
{
    public static void AddRetailFlowAuthentication(this WebApplicationBuilder builder)
    {
        builder.Logging.AddFilter("Microsoft.AspNetCore.Authentication.JwtBearer", LogLevel.None);
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.None);

        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        builder.Services.AddAuthorization(AccessPolicies.Configure);
        builder.Services.AddScoped<IAuthorizationHandler, ApplicationAuthorization>();
        builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<AuthenticationOptions>>((bearer, settings) =>
            {
                var authentication = settings.Value;
                bearer.Authority = authentication.Authority;
                bearer.MetadataAddress = $"{authentication.Authority.TrimEnd('/')}/.well-known/openid-configuration";
                bearer.RequireHttpsMetadata = true;
                bearer.BackchannelTimeout = TimeSpan.FromSeconds(10);
                bearer.RefreshOnIssuerKeyNotFound = true;
                bearer.MapInboundClaims = false;
                bearer.SaveToken = false;
                bearer.IncludeErrorDetails = false;
                bearer.TokenValidationParameters = new TokenValidationParameters
                {
                    RequireSignedTokens = true,
                    ValidateIssuerSigningKey = true,
                    ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                    ValidateIssuer = true,
                    ValidIssuer = authentication.Authority,
                    IssuerValidatorUsingConfiguration = ValidateIssuer,
                    ValidateAudience = true,
                    ValidAudience = authentication.Audience,
                    IgnoreTrailingSlashWhenValidatingAudience = false,
                    RequireExpirationTime = true,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromSeconds(30),
                    IncludeTokenOnFailedValidation = false,
                    LogTokenId = false,
                    LogValidationExceptions = false
                };
                bearer.Events = new JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        if (context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<HealthProbeEndpoint>() is not null)
                        {
                            context.NoResult();
                        }
                        return Task.CompletedTask;
                    },
                    OnTokenValidated = ValidateIdentityClaimsAsync
                };
            });
    }

    private static string ValidateIssuer(string issuer, SecurityToken _, TokenValidationParameters parameters,
        BaseConfiguration? configuration)
    {
        if (!string.Equals(issuer, parameters.ValidIssuer, StringComparison.Ordinal) ||
            !string.Equals(configuration?.Issuer, parameters.ValidIssuer, StringComparison.Ordinal))
        {
            throw new SecurityTokenInvalidIssuerException("The token and discovery issuers must match the configured authority.");
        }

        return issuer;
    }

    private static Task ValidateIdentityClaimsAsync(TokenValidatedContext context)
    {
        var now = (context.Options.TimeProvider ?? TimeProvider.System).GetUtcNow();
        var latestIssuedAt = now.Add(context.Options.TokenValidationParameters.ClockSkew).ToUnixTimeSeconds();

        if (context.SecurityToken is not JsonWebToken token ||
            !token.TryGetPayloadValue<string>(JwtRegisteredClaimNames.Sub, out var subject) ||
            string.IsNullOrWhiteSpace(subject) ||
            !token.TryGetPayloadValue<long>(JwtRegisteredClaimNames.Iat, out var issuedAt) ||
            issuedAt < 0 || issuedAt > latestIssuedAt || issuedAt >= new DateTimeOffset(token.ValidTo).ToUnixTimeSeconds())
        {
            context.Fail("The access token must contain a valid subject and issue time.");
        }

        return Task.CompletedTask;
    }
}
