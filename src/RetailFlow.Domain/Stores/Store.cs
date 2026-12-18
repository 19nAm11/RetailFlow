namespace RetailFlow.Domain.Stores;

public sealed class Store
{
    public const int MaxCodeLength = 64;
    public const int MaxNameLength = 200;
    public const int MaxLocationFieldLength = 100;
    public const int CountryCodeLength = 2;

    private Store()
    {
    }

    public Store(Guid id, string code, string name, string city, string? region, string countryCode, DateTime createdAtUtc)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("Store ID is required.", nameof(id));
        }

        Id = id;
        Code = NormalizeCode(code);
        SetDetails(name, city, region, countryCode);
        RequireUtc(createdAtUtc, nameof(createdAtUtc));
        CreatedAtUtc = createdAtUtc;
        UpdatedAtUtc = createdAtUtc;
        IsActive = true;
    }

    public Guid Id { get; private set; }
    public string Code { get; private set; } = null!;
    public string Name { get; private set; } = null!;
    public string City { get; private set; } = null!;
    public string? Region { get; private set; }
    public string CountryCode { get; private set; } = null!;
    public bool IsActive { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime UpdatedAtUtc { get; private set; }

    public void UpdateDetails(string name, string city, string? region, string countryCode, DateTime updatedAtUtc) =>
        Update(name, city, region, countryCode, IsActive, updatedAtUtc);

    public bool Update(string name, string city, string? region, string countryCode, bool isActive, DateTime updatedAtUtc)
    {
        ValidateUpdateTime(updatedAtUtc);
        if (!SetDetails(name, city, region, countryCode) && IsActive == isActive)
        {
            return false;
        }

        IsActive = isActive;
        UpdatedAtUtc = updatedAtUtc;
        return true;
    }

    public void SetActive(bool isActive, DateTime updatedAtUtc)
    {
        ValidateUpdateTime(updatedAtUtc);
        if (IsActive != isActive)
        {
            IsActive = isActive;
            UpdatedAtUtc = updatedAtUtc;
        }
    }

    public static string NormalizeCode(string code)
    {
        var trimmed = NormalizeText(code, MaxCodeLength, nameof(code));
        if (!char.IsAsciiLetterOrDigit(trimmed[0]) ||
            trimmed.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_')))
        {
            throw new ArgumentException("Store code must start with an ASCII letter or digit and may contain hyphens or underscores.", nameof(code));
        }

        return trimmed.ToUpperInvariant();
    }

    private bool SetDetails(string name, string city, string? region, string countryCode)
    {
        var normalizedName = NormalizeText(name, MaxNameLength, nameof(name));
        var normalizedCity = NormalizeText(city, MaxLocationFieldLength, nameof(city));
        var normalizedRegion = string.IsNullOrWhiteSpace(region)
            ? null
            : NormalizeText(region, MaxLocationFieldLength, nameof(region));
        var trimmedCountry = NormalizeText(countryCode, CountryCodeLength, nameof(countryCode));
        if (trimmedCountry.Length != CountryCodeLength || !trimmedCountry.All(char.IsAsciiLetter))
        {
            throw new ArgumentException("Country code must contain two ASCII letters.", nameof(countryCode));
        }

        var normalizedCountry = trimmedCountry.ToUpperInvariant();
        if (Name == normalizedName && City == normalizedCity && Region == normalizedRegion && CountryCode == normalizedCountry)
        {
            return false;
        }

        Name = normalizedName;
        City = normalizedCity;
        Region = normalizedRegion;
        CountryCode = normalizedCountry;
        return true;
    }

    private static string NormalizeText(string value, int maxLength, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        var normalized = value.Trim();
        if (normalized.Length > maxLength || normalized.Any(char.IsControl))
        {
            throw new ArgumentException($"Value must be at most {maxLength} characters and cannot contain control characters.", parameterName);
        }

        return normalized;
    }

    private void ValidateUpdateTime(DateTime updatedAtUtc)
    {
        RequireUtc(updatedAtUtc, nameof(updatedAtUtc));
        if (updatedAtUtc < UpdatedAtUtc)
        {
            throw new ArgumentException("Store update time cannot precede its last update.", nameof(updatedAtUtc));
        }
    }

    private static void RequireUtc(DateTime timestamp, string parameterName)
    {
        if (timestamp.Kind != DateTimeKind.Utc)
        {
            throw new ArgumentException("Store timestamps must use UTC.", parameterName);
        }
    }
}
