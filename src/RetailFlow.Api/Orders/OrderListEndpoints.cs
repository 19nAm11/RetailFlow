using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using RetailFlow.Api.Authentication;
using RetailFlow.Api.Http;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Orders;
using RetailFlow.Infrastructure.Persistence;

namespace RetailFlow.Api.Orders;

internal sealed record OrderListScope(Guid ActorId, bool AllStores, OrderListOptions Options);

internal sealed class OrderListCursor(IDataProtectionProvider provider)
    : ListCursor<OrderListScope, OrderListPosition>(provider, "RetailFlow.Api.OrderList.v1");

internal static class OrderListEndpoints
{
    private static readonly string[] QueryParameters = ["storeId", "status", "createdFrom", "createdBefore", "sort", "limit", "cursor"];

    public static void Map(WebApplication app) => app.MapGet("/api/v1/orders", ListAsync)
        .WithName("ListOrders")
        .WithTags("Orders")
        .WithSummary("List orders in visible stores")
        .WithDescription("""
            Returns order summaries with their recorded total and currency.
            Optionally filter by storeId, status, and UTC creation dates. createdFrom is inclusive and createdBefore is exclusive.
            Sort by createdAt or -createdAt (default). Use limit from 1 to 100 (default 25) and repeat the same options with nextCursor.
            """)
        .RequireAuthorization(AccessPolicies.Authenticated)
        .Produces<OrderPage>().ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden);

    private static async Task<IResult> ListAsync([AsParameters] OrderListRequest request, HttpContext http,
        IAuthorizationService authorization, StoreReadQueries reads, OrderListCursor cursor, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var query = http.Request.Query;
        var errors = new Dictionary<string, string[]>();
        if (query.Keys.Any(parameter => !QueryParameters.Contains(parameter, StringComparer.OrdinalIgnoreCase)))
        {
            errors["query"] = ["Use only storeId, status, createdFrom, createdBefore, sort, limit, and cursor."];
        }

        Guid? storeId = null;
        if (query.ContainsKey("storeId"))
        {
            if (Guid.TryParse(request.StoreId, out var id) && id != Guid.Empty)
            {
                storeId = id;
            }
            else
            {
                errors["storeId"] = ["Supply a nonempty UUID."];
            }
        }

        OrderStatus? status = request.Status switch
        {
            "reserved" => OrderStatus.Reserved,
            "confirmed" => OrderStatus.Confirmed,
            "cancelled" => OrderStatus.Cancelled,
            "expired" => OrderStatus.Expired,
            _ => null
        };
        if (query.ContainsKey("status") && status is null)
        {
            errors["status"] = ["Use reserved, confirmed, cancelled, or expired."];
        }

        var from = QueryTimestamp.ReadUtc(request.CreatedFrom, "createdFrom", query, errors);
        var before = QueryTimestamp.ReadUtc(request.CreatedBefore, "createdBefore", query, errors);
        if (from >= before)
        {
            errors["createdBefore"] = ["Supply a timestamp later than createdFrom."];
        }

        var sort = query.ContainsKey("sort") ? request.Sort : "-createdAt";
        if (sort is not ("createdAt" or "-createdAt"))
        {
            errors["sort"] = ["Use createdAt or -createdAt."];
        }

        var limit = 25;
        if (query.ContainsKey("limit") && (!int.TryParse(request.Limit, NumberStyles.None, CultureInfo.InvariantCulture, out limit) ||
                limit is < 1 or > 100))
        {
            errors["limit"] = ["Use an integer between 1 and 100."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        if (storeId is { } selectedStore)
        {
            var access = await authorization.AuthorizeAsync(http.User, new RequestedStores(http, [selectedStore]), AccessPolicies.StoreRead);
            if (!access.Succeeded)
            {
                return TypedResults.Forbid();
            }
        }

        var actor = ApplicationAuthorization.GetAccess(http);
        var options = new OrderListOptions(storeId, status, from, before, sort == "-createdAt", limit);
        var scope = new OrderListScope(actor.UserId, actor.CanAdminister, options);
        OrderListPosition? after = null;
        if (query.ContainsKey("cursor"))
        {
            after = cursor.Decode(request.Cursor ?? string.Empty, scope);
            if (after is null)
            {
                return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid cursor",
                    detail: "Use a valid cursor from a previous page with the same query options.",
                    extensions: new Dictionary<string, object?> { ["code"] = "invalid-cursor" });
            }
        }

        var orders = await reads.ListVisibleOrdersAsync(actor, options, after, cancellationToken);
        string? nextCursor = null;
        if (orders.Count > limit)
        {
            orders.RemoveAt(limit);
            var last = orders[^1];
            nextCursor = cursor.Encode(scope, new OrderListPosition(last.CreatedAt, last.Id));
        }

        return TypedResults.Ok(new OrderPage(orders, nextCursor));
    }

    private sealed class OrderListRequest
    {
        [FromQuery(Name = "storeId")]
        public string? StoreId { get; init; }

        [FromQuery(Name = "status")]
        public string? Status { get; init; }

        [FromQuery(Name = "createdFrom")]
        public string? CreatedFrom { get; init; }

        [FromQuery(Name = "createdBefore")]
        public string? CreatedBefore { get; init; }

        [FromQuery(Name = "sort")]
        public string? Sort { get; init; }

        [FromQuery(Name = "limit")]
        public string? Limit { get; init; }

        [FromQuery(Name = "cursor")]
        public string? Cursor { get; init; }
    }

    private sealed record OrderPage(IReadOnlyList<OrderSummary> Items, string? NextCursor);
}
