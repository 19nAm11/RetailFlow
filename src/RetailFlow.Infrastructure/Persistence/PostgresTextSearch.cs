using Microsoft.EntityFrameworkCore;
using RetailFlow.Domain.Catalog;

namespace RetailFlow.Infrastructure.Persistence;

internal static class PostgresTextSearch
{
    public const string UnicodeCollation = "pg_unicode_fast";

    public static string LiteralSubstringPattern(string search)
    {
        var escaped = search.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);
        return $"%{escaped}%";
    }

    public static IQueryable<Product> SearchByNameOrSku(this IQueryable<Product> products, string? search)
    {
        if (search is null)
        {
            return products;
        }

        var pattern = LiteralSubstringPattern(search);
        return products.Where(product => EF.Functions.ILike(EF.Functions.Collate(product.Name, UnicodeCollation), pattern, "\\") ||
            EF.Functions.ILike(EF.Functions.Collate(product.Sku, UnicodeCollation), pattern, "\\"));
    }
}
