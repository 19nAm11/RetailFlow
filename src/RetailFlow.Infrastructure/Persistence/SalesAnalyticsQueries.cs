using Microsoft.EntityFrameworkCore;
using RetailFlow.Domain.Orders;

namespace RetailFlow.Infrastructure.Persistence;

public sealed record SalesAnalyticsTotals(long OrdersCreated, long CompletedOrders, decimal CompletedSalesUsd, long UnitsSold,
    long CancelledOrders, long ExpiredOrders, long UnitsReserved, long UnitsReleased);

public sealed record ConfirmedSalesTotals(long CompletedOrders, decimal CompletedSalesUsd);

public sealed record ProductSalesTotals(Guid ProductId, string Sku, string Name, long UnitsSold, decimal CompletedSalesUsd);

public sealed record DailySalesTotals(DateOnly Date, long CompletedOrders, decimal CompletedSalesUsd);

public sealed record DailyOrderCounts(DateOnly Date, long Reserved, long Confirmed, long Cancelled, long Expired);

public sealed record DashboardLowStock(Guid StoreId, Guid ProductId, string Sku, string Name, int OnHand,
    int Reserved, int Available, int ReorderThreshold);

public sealed record DashboardOperations(long ActiveReservations, IReadOnlyList<DashboardLowStock> LowStock, bool HasMoreLowStock);

public sealed class SalesAnalyticsQueries(RetailFlowDbContext db)
{
    private const int LowStockPreviewSize = 6;

    public async Task<DashboardOperations> GetDashboardOperationsAsync(IReadOnlyList<Guid> storeIds, CancellationToken ct)
    {
        var activeReservations = await db.Orders.IgnoreAutoIncludes().LongCountAsync(order =>
            storeIds.Contains(order.StoreId) && order.Status == OrderStatus.Reserved, ct);
        var lowStock = await (from balance in db.Inventory.AsNoTracking()
                              join product in db.Products.AsNoTracking() on balance.ProductId equals product.Id
                              let available = balance.OnHand - balance.Reserved
                              where storeIds.Contains(balance.StoreId) && available <= balance.ReorderThreshold
                              orderby available - balance.ReorderThreshold, balance.StoreId, balance.ProductId
                              select new DashboardLowStock(balance.StoreId, balance.ProductId, product.Sku, product.Name,
                                  balance.OnHand, balance.Reserved, available, balance.ReorderThreshold))
            .Take(LowStockPreviewSize + 1).ToListAsync(ct);
        return new DashboardOperations(activeReservations, lowStock.Take(LowStockPreviewSize).ToArray(),
            lowStock.Count > LowStockPreviewSize);
    }

    public async Task<IReadOnlyList<DailyOrderCounts>> GetDailyOrdersAsync(IReadOnlyList<Guid> storeIds, DateOnly from, DateOnly to,
        bool includeEmpty, CancellationToken ct)
    {
        var fromUtc = from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var toUtc = to.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var days = await db.Database.SqlQuery<DailyOrderCounts>($"""
            SELECT (created_at AT TIME ZONE 'UTC')::date AS "Date",
                count(*) FILTER (WHERE status = 'pending') AS "Reserved",
                count(*) FILTER (WHERE status = 'confirmed') AS "Confirmed",
                count(*) FILTER (WHERE status = 'cancelled') AS "Cancelled",
                count(*) FILTER (WHERE status = 'expired') AS "Expired"
            FROM retailflow.orders
            WHERE store_id = ANY ({storeIds.ToArray()}) AND created_at >= {fromUtc} AND created_at < {toUtc}
            GROUP BY 1
            ORDER BY 1
            """).ToListAsync(ct);

        return includeEmpty ? FillDays(days, from, to, day => day.Date, date => new DailyOrderCounts(date, 0, 0, 0, 0)) : days;
    }

    public async Task<IReadOnlyList<DailySalesTotals>> GetDailySalesAsync(IReadOnlyList<Guid> storeIds, DateOnly from, DateOnly to,
        bool includeEmpty, CancellationToken ct)
    {
        var fromUtc = from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var toUtc = to.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var days = await db.Database.SqlQuery<DailySalesTotals>($"""
            SELECT (closed_at AT TIME ZONE 'UTC')::date AS "Date",
                count(*) AS "CompletedOrders", sum(total_amount) AS "CompletedSalesUsd"
            FROM retailflow.orders
            WHERE status = 'confirmed' AND store_id = ANY ({storeIds.ToArray()})
                AND closed_at >= {fromUtc} AND closed_at < {toUtc}
            GROUP BY 1
            ORDER BY 1
            """).ToListAsync(ct);

        return includeEmpty ? FillDays(days, from, to, day => day.Date, date => new DailySalesTotals(date, 0, 0m)) : days;
    }

    private static List<T> FillDays<T>(List<T> days, DateOnly from, DateOnly to, Func<T, DateOnly> dateOf, Func<DateOnly, T> empty)
    {
        var byDate = days.ToDictionary(dateOf);
        var filled = new List<T>(to.DayNumber - from.DayNumber);
        for (var date = from; date < to; date = date.AddDays(1))
        {
            filled.Add(byDate.TryGetValue(date, out var day) ? day : empty(date));
        }

        return filled;
    }

    /// <summary>Aggregates snapshotted order totals across stores already authorized by the caller.</summary>
    public Task<ConfirmedSalesTotals> GetConfirmedSalesAsync(IReadOnlyList<Guid> storeIds, DateTime fromUtc, DateTime toUtc, CancellationToken ct) =>
        db.Database.SqlQuery<ConfirmedSalesTotals>($"""
            SELECT count(*) AS "CompletedOrders", coalesce(sum(total_amount), 0) AS "CompletedSalesUsd"
            FROM retailflow.orders
            WHERE status = 'confirmed' AND store_id = ANY ({storeIds.ToArray()})
                AND closed_at >= {fromUtc} AND closed_at < {toUtc}
            """).SingleAsync(ct);

    /// <summary>Ranks products by units sold across stores already authorized by the caller.</summary>
    public Task<List<ProductSalesTotals>> GetTopProductsAsync(IReadOnlyList<Guid> storeIds, DateTime fromUtc, DateTime toUtc,
        int limit, CancellationToken ct) => db.Database.SqlQuery<ProductSalesTotals>($"""
            WITH ranked AS (
                SELECT i.product_id AS "ProductId", sum(i.quantity) AS "UnitsSold",
                    sum(i.quantity * i.unit_price) AS "CompletedSalesUsd"
                FROM retailflow.orders o
                JOIN retailflow.order_items i ON i.order_id = o.id AND i.store_id = o.store_id
                WHERE o.status = 'confirmed' AND o.store_id = ANY ({storeIds.ToArray()})
                    AND o.closed_at >= {fromUtc} AND o.closed_at < {toUtc}
                GROUP BY i.product_id
                ORDER BY "UnitsSold" DESC, "CompletedSalesUsd" DESC, "ProductId" ASC
                LIMIT {limit}
            )
            SELECT ranked.*, product.sku AS "Sku", product.name AS "Name"
            FROM ranked JOIN retailflow.products product ON product.id = ranked."ProductId"
            ORDER BY ranked."UnitsSold" DESC, ranked."CompletedSalesUsd" DESC, ranked."ProductId" ASC
            """).ToListAsync(ct);

    /// <summary>Returns totals for a half-open window across stores already authorized by the caller.</summary>
    public Task<SalesAnalyticsTotals> SummarizeAsync(Guid[] storeIds, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(storeIds);
        if (storeIds.Length == 0 || Array.IndexOf(storeIds, Guid.Empty) >= 0)
        {
            throw new ArgumentException("Supply at least one valid store ID.", nameof(storeIds));
        }

        if (from.Ticks % TimeSpan.TicksPerMicrosecond != 0 || to.Ticks % TimeSpan.TicksPerMicrosecond != 0)
        {
            throw new ArgumentException("Both window boundaries must have microsecond precision or coarser.");
        }

        if (from >= to)
        {
            throw new ArgumentOutOfRangeException(nameof(to), "The end of the window must follow its start.");
        }

        var fromUtc = from.UtcDateTime;
        var toUtc = to.UtcDateTime;
        return db.Database.SqlQuery<SalesAnalyticsTotals>($"""
            WITH scoped_orders AS (
                SELECT id, store_id, status,
                    created_at >= {fromUtc} AND created_at < {toUtc} AS created_in_window,
                    closed_at >= {fromUtc} AND closed_at < {toUtc} AS closed_in_window
                FROM retailflow.orders
                WHERE store_id = ANY ({storeIds})
                    AND ((created_at >= {fromUtc} AND created_at < {toUtc}) OR (closed_at >= {fromUtc} AND closed_at < {toUtc}))
            )
            SELECT count(*) FILTER (WHERE o.created_in_window) AS "OrdersCreated",
                count(*) FILTER (WHERE o.closed_in_window AND o.status = 'confirmed') AS "CompletedOrders",
                coalesce(sum(i.line_total) FILTER (WHERE o.closed_in_window AND o.status = 'confirmed'), 0) AS "CompletedSalesUsd",
                coalesce(sum(i.units) FILTER (WHERE o.closed_in_window AND o.status = 'confirmed'), 0)::bigint AS "UnitsSold",
                count(*) FILTER (WHERE o.closed_in_window AND o.status = 'cancelled') AS "CancelledOrders",
                count(*) FILTER (WHERE o.closed_in_window AND o.status = 'expired') AS "ExpiredOrders",
                coalesce(sum(i.units) FILTER (WHERE o.created_in_window), 0)::bigint AS "UnitsReserved",
                coalesce(sum(i.units) FILTER (WHERE o.closed_in_window AND o.status IN ('cancelled', 'expired')), 0)::bigint AS "UnitsReleased"
            FROM scoped_orders o
            CROSS JOIN LATERAL (
                SELECT sum(quantity) AS units, sum(quantity * unit_price) AS line_total
                FROM retailflow.order_items WHERE order_id = o.id AND store_id = o.store_id
            ) i
            """).SingleAsync(ct);
    }
}
