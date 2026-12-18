namespace RetailFlow.Application.Catalog;

public sealed record UpdateProductCommand(Guid Id, string? Name, string? Description, bool HasDescription, decimal? UnitPrice, bool? IsActive);

public abstract record UpdateProductResult
{
    public sealed record Success(ProductResponse Product, bool Changed) : UpdateProductResult;
    public sealed record Invalid(string Field, string Message) : UpdateProductResult;
    public sealed record Missing : UpdateProductResult;
    public sealed record Conflict : UpdateProductResult;
}

public sealed class UpdateProduct(IProductCatalog catalog)
{
    public async Task<UpdateProductResult> ExecuteAsync(UpdateProductCommand command, CancellationToken cancellationToken)
    {
        var product = await catalog.FindForUpdateAsync(command.Id, cancellationToken);
        if (product is null)
        {
            return new UpdateProductResult.Missing();
        }

        var now = DateTime.UtcNow;
        var updatedAt = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        if (updatedAt < product.UpdatedAtUtc)
        {
            updatedAt = product.UpdatedAtUtc;
        }

        bool changed;
        try
        {
            changed = product.Update(command.Name, command.Description, command.HasDescription, command.UnitPrice, command.IsActive, updatedAt);
        }
        catch (ArgumentException error) when (error.ParamName is "name" or "description" or "unitPrice")
        {
            return new UpdateProductResult.Invalid(error.ParamName, ProductFieldValidation.Message(error.ParamName));
        }

        return !changed || await catalog.TrySaveUpdateAsync(product, cancellationToken)
            ? new UpdateProductResult.Success(ProductResponse.From(product), changed)
            : new UpdateProductResult.Conflict();
    }
}
