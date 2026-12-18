using RetailFlow.Domain.Catalog;

namespace RetailFlow.Application.Catalog;

internal static class ProductFieldValidation
{
    public static string Message(string field) => field switch
    {
        "sku" => $"Supply a nonblank SKU up to {Product.MaxSkuLength} characters without control characters.",
        "name" => $"Supply a nonblank name up to {Product.MaxNameLength} characters without control characters.",
        "description" => $"Use at most {Product.MaxDescriptionLength} characters and omit NUL characters.",
        "unitPrice" => FormattableString.Invariant($"Supply a USD price between 0.00 and {Product.MaxUnitPrice:F2} in whole cents."),
        _ => throw new ArgumentOutOfRangeException(nameof(field))
    };
}
