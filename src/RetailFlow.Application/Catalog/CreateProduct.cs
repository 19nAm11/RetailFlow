using RetailFlow.Domain.Catalog;

namespace RetailFlow.Application.Catalog;

public sealed record CreateProductCommand(string Sku, string Name, decimal UnitPrice, string? Description, bool IsActive);

public interface IProductCatalog
{
    /// <summary>Persists a new product and returns false when the normalized SKU is already in use.</summary>
    Task<bool> TryAddAsync(Product product, CancellationToken cancellationToken);

    Task<ProductResponse?> GetDetailsAsync(Guid productId, CancellationToken cancellationToken);

    Task<List<ProductListItem>> ListAsync(ProductListOptions options, ProductListPosition? after, CancellationToken cancellationToken);

    Task<StoreProductSummary?> GetStoreProductAsync(Guid productId, CancellationToken cancellationToken);


    Task<Product?> FindForUpdateAsync(Guid productId, CancellationToken cancellationToken);

    /// <summary>Saves a tracked product and returns false if its version has changed.</summary>
    Task<bool> TrySaveUpdateAsync(Product product, CancellationToken cancellationToken);
}

public abstract record CreateProductResult
{
    public sealed record Created(Product Product) : CreateProductResult;
    public sealed record Invalid(string Field, string Message) : CreateProductResult;
    public sealed record DuplicateSku : CreateProductResult;
}

public sealed class CreateProduct(IProductCatalog catalog)
{
    public async Task<CreateProductResult> ExecuteAsync(CreateProductCommand command, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        // PostgreSQL timestamps have microsecond precision. Use the same value in POST and subsequent reads.
        var createdAt = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        Product product;
        try
        {
            product = new Product(Guid.NewGuid(), command.Sku, command.Name, command.Description, command.UnitPrice, createdAt);
            product.SetActive(command.IsActive, createdAt);
        }
        catch (ArgumentException error) when (error.ParamName is "sku" or "name" or "description" or "unitPrice")
        {
            return new CreateProductResult.Invalid(error.ParamName, ProductFieldValidation.Message(error.ParamName));
        }

        return await catalog.TryAddAsync(product, cancellationToken)
            ? new CreateProductResult.Created(product)
            : new CreateProductResult.DuplicateSku();
    }
}
