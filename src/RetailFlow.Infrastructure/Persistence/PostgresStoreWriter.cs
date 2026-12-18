using Microsoft.EntityFrameworkCore;
using Npgsql;
using RetailFlow.Application.Stores;
using RetailFlow.Domain.Stores;

namespace RetailFlow.Infrastructure.Persistence;

internal sealed class PostgresStoreWriter(RetailFlowDbContext db) : IStoreWriter
{
    public Task<Store?> FindAsync(Guid storeId, CancellationToken cancellationToken) =>
        db.Stores.SingleOrDefaultAsync(store => store.Id == storeId, cancellationToken);

    public async Task<bool> TryAddAsync(Store store, CancellationToken cancellationToken)
    {
        var entry = db.Stores.Add(store);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
        { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "uq_stores_code" })
        {
            entry.State = EntityState.Detached;
            return false;
        }
    }

    public async Task<bool> TrySaveUpdateAsync(Store store, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            db.Entry(store).State = EntityState.Detached;
            return false;
        }
    }
}
