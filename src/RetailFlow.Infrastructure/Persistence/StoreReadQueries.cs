using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Application.Access;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Orders;
using RetailFlow.Domain.Stores;

namespace RetailFlow.Infrastructure.Persistence;

public sealed record StoreDetails(Guid Id, string Code, string Name, string City, string? Region, string CountryCode,
    bool IsActive, DateTime CreatedAt, DateTime UpdatedAt);

public sealed record StoreDirectoryFilter(string? Code, string? Search, bool? IsActive);

public sealed record StorePagePosition(string Code, Guid Id);

public sealed record StoreOrderSummary(Guid StoreId, long Pending, long Confirmed, long Cancelled, long Expired);

public sealed class StoreReadQueries(RetailFlowDbContext db)
{
    private static readonly Expression<Func<Store, StoreDetails>> ProjectStore = store => new StoreDetails(
        store.Id, store.Code, store.Name, store.City, store.Region, store.CountryCode, store.IsActive,
        store.CreatedAtUtc, store.UpdatedAtUtc);

    public Task<StoreDetails?> GetStoreAsync(ApplicationAccess actor, Guid storeId, CancellationToken cancellationToken) =>
        VisibleStores(actor).Where(store => store.Id == storeId)
            .Select(ProjectStore).SingleOrDefaultAsync(cancellationToken);

    public async Task<List<StoreDetails>> ListStoresAsync(ApplicationAccess actor, StoreDirectoryFilter filter, bool descending,
        StorePagePosition? after, int limit, CancellationToken cancellationToken)
    {
        var stores = VisibleStores(actor);
        if (filter.Code is { } code)
        {
            stores = stores.Where(store => store.Code == code);
        }
        if (filter.IsActive is { } active)
        {
            stores = stores.Where(store => store.IsActive == active);
        }
        if (filter.Search is { } search)
        {
            var pattern = PostgresTextSearch.LiteralSubstringPattern(search);
            const string collation = PostgresTextSearch.UnicodeCollation;
            stores = stores.Where(store => EF.Functions.ILike(EF.Functions.Collate(store.Code, collation), pattern, "\\") ||
                EF.Functions.ILike(EF.Functions.Collate(store.Name, collation), pattern, "\\") ||
                EF.Functions.ILike(EF.Functions.Collate(store.City, collation), pattern, "\\"));
        }

        if (after is not null)
        {
            var lastCode = after.Code;
            var lastId = after.Id;
            stores = descending
                ? stores.Where(store => EF.Functions.LessThan(ValueTuple.Create(store.Code, store.Id), ValueTuple.Create(lastCode, lastId)))
                : stores.Where(store => EF.Functions.GreaterThan(ValueTuple.Create(store.Code, store.Id), ValueTuple.Create(lastCode, lastId)));
        }

        var ordered = descending ? stores.OrderByDescending(store => store.Code).ThenByDescending(store => store.Id)
            : stores.OrderBy(store => store.Code).ThenBy(store => store.Id);
        return await ordered.Take(limit + 1).Select(ProjectStore)
            .ToListAsync(cancellationToken);
    }

    private IQueryable<Store> VisibleStores(ApplicationAccess actor) => db.Stores.AsNoTracking()
        .Where(store => db.UserAccounts.Any(user => user.Id == actor.UserId && user.DisabledAt == null &&
            !db.PendingAccess.Any(pending => pending.UserId == user.Id) &&
            ((actor.CanAdminister && user.IsAdmin) || (store.IsActive && db.StoreMemberships.Any(membership =>
                membership.UserId == user.Id && membership.StoreId == store.Id && membership.RevokedAt == null)))));

    public Task<OrderDetails?> GetOrderAsync(Guid storeId, Guid orderId, CancellationToken cancellationToken) =>
        ProjectOrders(db.Orders.AsNoTracking().Where(order => order.StoreId == storeId && order.Id == orderId))
            .SingleOrDefaultAsync(cancellationToken);

    public Task<OrderDetails?> GetVisibleOrderAsync(ApplicationAccess actor, Guid orderId, CancellationToken cancellationToken) =>
        ProjectOrders(VisibleOrders(actor).Where(order => order.Id == orderId)).SingleOrDefaultAsync(cancellationToken);

    public Task<Guid?> GetVisibleOrderStoreIdAsync(ApplicationAccess actor, Guid orderId, CancellationToken cancellationToken) =>
        VisibleOrders(actor).Where(order => order.Id == orderId)
            .Select(order => (Guid?)order.StoreId).SingleOrDefaultAsync(cancellationToken);

    public Task<OrderEventHistory?> GetVisibleOrderEventsAsync(ApplicationAccess actor, Guid orderId, CancellationToken cancellationToken) =>
        VisibleOrders(actor).Where(order => order.Id == orderId)
            .Select(order => new OrderEventHistory(order.Id,
                db.OrderEvents.Where(row => row.OrderId == order.Id).OrderBy(row => row.Sequence)
                    .Select(row => new OrderEventDetails(row.Sequence, row.EventType, row.OccurredAtUtc,
                        new OrderEventActor(row.ActorUserId.HasValue ? "user" : "worker", row.ActorUserId, row.ProcessName),
                        row.CorrelationId)).ToArray()))
            .SingleOrDefaultAsync(cancellationToken);

    public Task<List<OrderSummary>> ListVisibleOrdersAsync(ApplicationAccess actor, OrderListOptions options,
        OrderListPosition? after, CancellationToken cancellationToken)
    {
        var orders = VisibleOrders(actor);
        if (options.StoreId is { } storeId)
        {
            orders = orders.Where(order => order.StoreId == storeId);
        }

        if (options.Status is { } status)
        {
            orders = orders.Where(order => order.Status == status);
        }

        if (options.CreatedFrom is { } from)
        {
            orders = orders.Where(order => order.CreatedAtUtc >= from);
        }

        if (options.CreatedBefore is { } before)
        {
            orders = orders.Where(order => order.CreatedAtUtc < before);
        }

        if (after is not null)
        {
            var time = after.CreatedAt;
            var id = after.Id;
            orders = options.Descending
                ? orders.Where(order => EF.Functions.LessThan(ValueTuple.Create(order.CreatedAtUtc, order.Id), ValueTuple.Create(time, id)))
                : orders.Where(order => EF.Functions.GreaterThan(ValueTuple.Create(order.CreatedAtUtc, order.Id), ValueTuple.Create(time, id)));
        }

        var sorted = options.Descending
            ? orders.OrderByDescending(order => order.CreatedAtUtc).ThenByDescending(order => order.Id)
            : orders.OrderBy(order => order.CreatedAtUtc).ThenBy(order => order.Id);
        return sorted.Take(options.Limit + 1)
            .Select(order => new OrderSummary(order.Id, order.StoreId, order.Status, order.CreatedAtUtc, order.ExpiresAtUtc,
                order.ClosedAtUtc, order.TotalAmount, order.Currency))
            .ToListAsync(cancellationToken);
    }

    private IQueryable<Order> VisibleOrders(ApplicationAccess actor)
    {
        var stores = VisibleStores(actor);
        return db.Orders.AsNoTracking().IgnoreAutoIncludes().Where(order => stores.Any(store => store.Id == order.StoreId));
    }

    private IQueryable<OrderDetails> ProjectOrders(IQueryable<Order> orders) =>
        orders.Select(order => new OrderDetails(order.Id, order.StoreId, order.Status, order.TotalAmount, order.Currency,
            order.CreatedAtUtc, order.ExpiresAtUtc, order.ClosedAtUtc,
            (from item in order.Items
             join product in db.Products on item.ProductId equals product.Id
             orderby product.Sku
             select new OrderLineDetails(item.ProductId, product.Sku, item.Quantity, item.UnitPrice, item.UnitPrice * item.Quantity))
            .ToArray()));

    public async Task<StoreOrderSummary[]> GetOrderSummariesAsync(IReadOnlyList<Guid> storeIds, DateTime from, DateTime to,
        CancellationToken cancellationToken)
    {
        var counts = await db.Orders.AsNoTracking()
            .Where(order => storeIds.Contains(order.StoreId) && order.CreatedAtUtc >= from && order.CreatedAtUtc < to)
            .GroupBy(order => order.StoreId)
            .Select(group => new StoreOrderSummary(group.Key,
                group.LongCount(order => order.Status == OrderStatus.Reserved),
                group.LongCount(order => order.Status == OrderStatus.Confirmed),
                group.LongCount(order => order.Status == OrderStatus.Cancelled),
                group.LongCount(order => order.Status == OrderStatus.Expired)))
            .ToDictionaryAsync(summary => summary.StoreId, cancellationToken);

        return storeIds.Select(id => counts.TryGetValue(id, out var summary) ? summary : new StoreOrderSummary(id, 0, 0, 0, 0)).ToArray();
    }
}
