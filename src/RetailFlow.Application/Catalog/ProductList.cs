namespace RetailFlow.Application.Catalog;

public sealed record ProductListOptions(string? Search, bool? IsActive, bool SortByName, bool Descending, int Limit,
    string? ExactSku = null);

public sealed record ProductListPosition(string Key, Guid Id);

public sealed record ProductListItem(Guid Id, string Sku, string Name, decimal UnitPrice, string Currency, bool IsActive);

public sealed record StoreProductSummary(Guid Id, string Sku, string Name);
