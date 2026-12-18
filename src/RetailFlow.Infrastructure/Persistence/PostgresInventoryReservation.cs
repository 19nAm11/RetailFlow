using Microsoft.EntityFrameworkCore;
using RetailFlow.Domain.Inventory;

namespace RetailFlow.Infrastructure.Persistence;

public static class PostgresInventoryReservation
{
    /// <summary>
    /// Updates one inventory row in the caller's transaction. Returns the resulting balance without tracking it,
    /// or null when the row is missing or has insufficient available stock.
    /// </summary>
    public static async Task<InventoryBalance?> TryReserveAsync(RetailFlowDbContext db,
        Guid storeId, Guid productId, int quantity, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quantity);
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Stock reservations require an explicit database transaction.");
        }

        var balances = await db.Inventory.FromSqlInterpolated($"""
            UPDATE retailflow.inventory
            SET reserved = reserved + {quantity}, updated_at = greatest(updated_at, clock_timestamp())
            WHERE store_id = {storeId} AND product_id = {productId}
                AND on_hand - reserved >= {quantity}
            RETURNING store_id, product_id, on_hand, reserved, reorder_threshold, updated_at
            """).AsNoTracking().ToListAsync(cancellationToken);
        return balances.SingleOrDefault();
    }
}
