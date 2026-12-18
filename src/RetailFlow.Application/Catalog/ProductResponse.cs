using RetailFlow.Domain.Catalog;

namespace RetailFlow.Application.Catalog;

public sealed record ProductResponse(Guid Id, string Sku, string Name, string? Description, decimal UnitPrice, string Currency,
    bool IsActive, DateTime CreatedAt, DateTime UpdatedAt)
{
    public static ProductResponse From(Product product) => new(product.Id, product.Sku, product.Name, product.Description,
        product.UnitPrice, product.Currency, product.IsActive, product.CreatedAtUtc, product.UpdatedAtUtc);
}
