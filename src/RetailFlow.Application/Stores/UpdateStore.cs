using RetailFlow.Domain.Stores;

namespace RetailFlow.Application.Stores;

public sealed record UpdateStoreCommand(Guid Id, string? Name, string? City, string? CountryCode, string? Region,
    bool HasRegion, bool? IsActive);

public abstract record UpdateStoreResult
{
    public sealed record Success(Store Store, bool Changed) : UpdateStoreResult;
    public sealed record Invalid(string Field, string Message) : UpdateStoreResult;
    public sealed record Missing : UpdateStoreResult;
    public sealed record Conflict : UpdateStoreResult;
}

public sealed class UpdateStore(IStoreWriter stores)
{
    public async Task<UpdateStoreResult> ExecuteAsync(UpdateStoreCommand command, CancellationToken cancellationToken)
    {
        var store = await stores.FindAsync(command.Id, cancellationToken);
        if (store is null)
        {
            return new UpdateStoreResult.Missing();
        }

        var now = DateTime.UtcNow;
        var updatedAt = now < store.UpdatedAtUtc ? store.UpdatedAtUtc : now;
        bool changed;
        try
        {
            changed = store.Update(command.Name ?? store.Name, command.City ?? store.City,
                command.HasRegion ? command.Region : store.Region, command.CountryCode ?? store.CountryCode,
                command.IsActive ?? store.IsActive, updatedAt);
        }
        catch (ArgumentException error) when (error.ParamName is "name" or "city" or "region" or "countryCode")
        {
            return new UpdateStoreResult.Invalid(error.ParamName, StoreFieldValidation.Message(error.ParamName));
        }

        return !changed || await stores.TrySaveUpdateAsync(store, cancellationToken)
            ? new UpdateStoreResult.Success(store, changed)
            : new UpdateStoreResult.Conflict();
    }
}
