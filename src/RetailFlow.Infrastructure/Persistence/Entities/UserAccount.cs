namespace RetailFlow.Infrastructure.Persistence.Entities;

public sealed class UserAccount
{
    public const int MaxIssuerLength = 512;
    public const int MaxSubjectLength = 255;

    public Guid Id { get; init; }
    public required string IdentityIssuer { get; init; }
    public required string IdentitySubject { get; init; }
    public bool IsAdmin { get; set; }
    public DateTime CreatedAt { get; init; }
    public DateTime? DisabledAt { get; set; }

    public static bool IsValidIssuer(string? issuer) => IsValidIdentityValue(issuer, MaxIssuerLength);

    public static bool IsValidSubject(string? subject) => IsValidIdentityValue(subject, MaxSubjectLength);

    private static bool IsValidIdentityValue(string? value, int maxLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength && !value.Contains('\0');
}
