namespace RetailFlow.Domain.Catalog;

public sealed class Product
{
    public const int MaxSkuLength = 64;
    public const int MaxNameLength = 200;
    public const int MaxDescriptionLength = 1_000;
    public const string UsdCurrency = "USD";
    public const int UnitPriceScale = 2;
    public const decimal MaxUnitPrice = 9_999_999_999.99m;

    private Product()
    {
    }

    public Product(Guid id, string sku, string name, string? description, decimal unitPrice, DateTime createdAtUtc)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("Product ID is required.", nameof(id));
        }

        ValidateUnitPrice(unitPrice);
        RequireUtc(createdAtUtc, nameof(createdAtUtc));
        Id = id;
        Sku = NormalizeSku(sku);
        Name = NormalizeRequiredText(name, MaxNameLength, nameof(name));
        Description = NormalizeDescription(description);
        UnitPrice = unitPrice;
        IsActive = true;
        CreatedAtUtc = createdAtUtc;
        UpdatedAtUtc = createdAtUtc;
    }

    public Guid Id { get; private set; }
    public string Sku { get; private set; } = null!;
    public string Name { get; private set; } = null!;
    public string? Description { get; private set; }
    public decimal UnitPrice { get; private set; }
    public string Currency { get; private set; } = UsdCurrency;
    public bool IsActive { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime UpdatedAtUtc { get; private set; }

    public static string NormalizeSku(string sku) =>
        NormalizeRequiredText(sku, MaxSkuLength, nameof(sku)).ToUpperInvariant();

    public void UpdateDetails(string name, string? description, DateTime updatedAtUtc)
    {
        ValidateUpdateTime(updatedAtUtc);
        ApplyChanges(NormalizeRequiredText(name, MaxNameLength, nameof(name)), NormalizeDescription(description),
            UnitPrice, IsActive, updatedAtUtc);
    }

    public void SetUnitPrice(decimal unitPrice, DateTime updatedAtUtc)
    {
        ValidateUpdateTime(updatedAtUtc);
        ValidateUnitPrice(unitPrice);
        ApplyChanges(Name, Description, unitPrice, IsActive, updatedAtUtc);
    }

    public void SetActive(bool isActive, DateTime updatedAtUtc)
    {
        ValidateUpdateTime(updatedAtUtc);
        ApplyChanges(Name, Description, UnitPrice, isActive, updatedAtUtc);
    }

    public bool Update(string? name, string? description, bool hasDescription, decimal? unitPrice, bool? isActive, DateTime updatedAtUtc)
    {
        ValidateUpdateTime(updatedAtUtc);
        var newName = name is null ? Name : NormalizeRequiredText(name, MaxNameLength, nameof(name));
        var newDescription = hasDescription ? NormalizeDescription(description) : Description;
        if (unitPrice is decimal price)
        {
            ValidateUnitPrice(price);
        }

        return ApplyChanges(newName, newDescription, unitPrice ?? UnitPrice, isActive ?? IsActive, updatedAtUtc);
    }

    private bool ApplyChanges(string name, string? description, decimal unitPrice, bool isActive, DateTime updatedAtUtc)
    {
        if (Name == name && Description == description && UnitPrice == unitPrice && IsActive == isActive)
        {
            return false;
        }

        Name = name;
        Description = description;
        UnitPrice = unitPrice;
        IsActive = isActive;
        UpdatedAtUtc = updatedAtUtc;
        return true;
    }

    private static string NormalizeRequiredText(string value, int maxLength, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        var trimmed = value.Trim();
        if (trimmed.Length > maxLength || trimmed.Any(char.IsControl))
        {
            throw new ArgumentException($"Value must be at most {maxLength} characters and cannot contain control characters.", parameterName);
        }

        return trimmed;
    }

    private static string? NormalizeDescription(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return null;
        }

        var trimmed = description.Trim();
        if (trimmed.Length > MaxDescriptionLength || trimmed.Contains('\0'))
        {
            throw new ArgumentException("Description must be at most 1,000 characters and cannot contain a NUL character.", nameof(description));
        }

        return trimmed;
    }

    internal static void ValidateUnitPrice(decimal unitPrice)
    {
        if (unitPrice < 0 || unitPrice > MaxUnitPrice || decimal.Round(unitPrice, UnitPriceScale) != unitPrice)
        {
            throw new ArgumentOutOfRangeException(nameof(unitPrice), "Unit price must be between USD 0.00 and 9,999,999,999.99 in whole cents.");
        }
    }

    private void ValidateUpdateTime(DateTime updatedAtUtc)
    {
        RequireUtc(updatedAtUtc, nameof(updatedAtUtc));
        if (updatedAtUtc < UpdatedAtUtc)
        {
            throw new ArgumentException("Product update time cannot precede its last update.", nameof(updatedAtUtc));
        }
    }

    private static void RequireUtc(DateTime timestamp, string parameterName)
    {
        if (timestamp.Kind != DateTimeKind.Utc)
        {
            throw new ArgumentException("Product timestamps must use UTC.", parameterName);
        }
    }
}
