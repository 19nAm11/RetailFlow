using Microsoft.EntityFrameworkCore;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Orders;

namespace RetailFlow.Infrastructure.Persistence;

public static class PostgresOrderPricing
{
    /// <summary>
    /// Returns order items in product ID order after the caller locks the store and before it locks inventory.
    /// Construct the order from these items and save it with its reservations in the same transaction.
    /// </summary>
    public static async Task<OrderItem[]> SnapshotItemsAsync(RetailFlowDbContext db,
        IEnumerable<(Guid ProductId, int Quantity)> lines, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Order price snapshots require the order creation transaction.");
        }

        var cart = OrderCart.Normalize(lines);
        var productIds = cart.Select(line => line.ProductId).ToArray();
        // SHARE blocks catalog price and activation changes until the order commits.
        var products = await db.Database.SqlQuery<CatalogPrice>($"""
            SELECT id AS "ProductId", unit_price AS "UnitPrice", currency AS "Currency", is_active AS "IsActive"
            FROM retailflow.products
            WHERE id = ANY ({productIds})
            ORDER BY id
            FOR SHARE
            """).ToListAsync(cancellationToken);

        var activeIds = products.Where(product => product.IsActive).Select(product => product.ProductId).ToHashSet();
        foreach (var (productId, _) in cart)
        {
            if (!activeIds.Contains(productId))
            {
                throw new OrderProductUnavailableException(productId);
            }
        }

        // Reuse PostgreSQL's UUID order for the subsequent inventory updates and closure locks.
        var quantities = cart.ToDictionary(line => line.ProductId, line => line.Quantity);
        return products.Select(product =>
        {
            if (product.Currency != Product.UsdCurrency)
            {
                throw new InvalidOperationException("Order pricing requires a USD catalog price.");
            }

            return new OrderItem(product.ProductId, quantities[product.ProductId], product.UnitPrice);
        }).ToArray();
    }

    private sealed record CatalogPrice(Guid ProductId, decimal UnitPrice, string Currency, bool IsActive);
}
