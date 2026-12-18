using Microsoft.EntityFrameworkCore;
using Npgsql;
using RetailFlow.Application.Catalog;
using RetailFlow.Domain.Catalog;

namespace RetailFlow.Infrastructure.Persistence;

internal sealed class PostgresProductCatalog(RetailFlowDbContext db) : IProductCatalog
{
    internal const string UniqueSkuConstraint = "uq_products_sku";

    public async Task<bool> TryAddAsync(Product product, CancellationToken cancellationToken)
    {
        var entry = db.Products.Add(product);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException
        { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: UniqueSkuConstraint })
        {
            entry.State = EntityState.Detached;
            return false;
        }
    }

    public Task<ProductResponse?> GetDetailsAsync(Guid productId, CancellationToken cancellationToken) =>
        db.Products.AsNoTracking().Where(product => product.Id == productId)
            .Select(product => new ProductResponse(product.Id, product.Sku, product.Name, product.Description,
                product.UnitPrice, product.Currency, product.IsActive, product.CreatedAtUtc, product.UpdatedAtUtc))
            .SingleOrDefaultAsync(cancellationToken);

    public Task<Product?> FindForUpdateAsync(Guid productId, CancellationToken cancellationToken) =>
        db.Products.SingleOrDefaultAsync(product => product.Id == productId, cancellationToken);

    public Task<StoreProductSummary?> GetStoreProductAsync(Guid productId, CancellationToken cancellationToken) =>
        db.Products.AsNoTracking().Where(product => product.Id == productId)
            .Select(product => new StoreProductSummary(product.Id, product.Sku, product.Name)).SingleOrDefaultAsync(cancellationToken);

    public async Task<bool> TrySaveUpdateAsync(Product product, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            db.Entry(product).State = EntityState.Detached;
            return false;
        }
    }

    public Task<List<ProductListItem>> ListAsync(ProductListOptions options, ProductListPosition? after, CancellationToken cancellationToken)
    {
        var products = db.Products.AsNoTracking().SearchByNameOrSku(options.Search);

        if (options.ExactSku is { } sku)
        {
            products = products.Where(product => product.Sku == sku);
        }

        if (options.IsActive is { } isActive)
        {
            products = products.Where(product => product.IsActive == isActive);
        }

        var keyed = options.SortByName ? products.Select(product => new { Product = product, Key = product.Name })
            : products.Select(product => new { Product = product, Key = product.Sku });
        if (after is not null)
        {
            var key = after.Key;
            var id = after.Id;
            keyed = options.Descending
                ? keyed.Where(row => EF.Functions.LessThan(ValueTuple.Create(row.Key, row.Product.Id), ValueTuple.Create(key, id)))
                : keyed.Where(row => EF.Functions.GreaterThan(ValueTuple.Create(row.Key, row.Product.Id), ValueTuple.Create(key, id)));
        }

        var ordered = options.Descending ? keyed.OrderByDescending(row => row.Key).ThenByDescending(row => row.Product.Id)
            : keyed.OrderBy(row => row.Key).ThenBy(row => row.Product.Id);
        return ordered.Take(options.Limit + 1).Select(row => new ProductListItem(row.Product.Id, row.Product.Sku, row.Product.Name,
            row.Product.UnitPrice, row.Product.Currency, row.Product.IsActive)).ToListAsync(cancellationToken);
    }
}
