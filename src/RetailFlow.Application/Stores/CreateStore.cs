using RetailFlow.Domain.Stores;

namespace RetailFlow.Application.Stores;

public sealed record CreateStoreCommand(string Code, string Name, string City, string CountryCode, string? Region);

public interface IStoreWriter
{
    /// <summary>Persists a new store and returns false when the normalized code is already in use.</summary>
    Task<bool> TryAddAsync(Store store, CancellationToken cancellationToken);

    Task<Store?> FindAsync(Guid storeId, CancellationToken cancellationToken);

    /// <summary>Saves a tracked store and returns false when a concurrent change prevents the write.</summary>
    Task<bool> TrySaveUpdateAsync(Store store, CancellationToken cancellationToken);
}

public abstract record CreateStoreResult
{
    public sealed record Created(Store Store) : CreateStoreResult;
    public sealed record Invalid(string Field, string Message) : CreateStoreResult;
    public sealed record DuplicateCode : CreateStoreResult;
}

public sealed class CreateStore(IStoreWriter stores)
{
    public async Task<CreateStoreResult> ExecuteAsync(CreateStoreCommand command, CancellationToken cancellationToken)
    {
        Store store;
        try
        {
            store = new Store(Guid.NewGuid(), command.Code, command.Name, command.City, command.Region, command.CountryCode,
                DateTime.UtcNow);
        }
        catch (ArgumentException error) when (error.ParamName is "code" or "name" or "city" or "region" or "countryCode")
        {
            return new CreateStoreResult.Invalid(error.ParamName, StoreFieldValidation.Message(error.ParamName));
        }

        return await stores.TryAddAsync(store, cancellationToken)
            ? new CreateStoreResult.Created(store)
            : new CreateStoreResult.DuplicateCode();
    }
}
