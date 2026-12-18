namespace RetailFlow.Infrastructure.Configuration;

public sealed class AuthenticationOptions
{
    public const string SectionName = "Authentication";

    public string Authority { get; set; } = string.Empty;

    public string Audience { get; set; } = string.Empty;
    public string? AdminMfaAcr { get; set; }
    public string? AdminMfaTimestampClaim { get; set; }
}
