using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using RetailFlow.Api.Authentication;
using RetailFlow.Api.Http;
using RetailFlow.Application.Catalog;
using RetailFlow.Application.Inventory;
using RetailFlow.Domain.Catalog;

namespace RetailFlow.Api.Inventory;

internal sealed record InventoryListScope(Guid ActorId, Guid StoreId, InventoryListOptions Options);

internal sealed class InventoryListCursor(IDataProtectionProvider provider)
    : ListCursor<InventoryListScope, ProductListPosition>(provider, "RetailFlow.Api.InventoryList.v1", maxCursorLength: 4096);

internal static class InventoryListEndpoints
{
    private const int DefaultPageSize = 25;
    private const int MaxPageSize = 100;
    private static readonly string[] QueryParameters = ["sku", "search", "sort", "limit", "cursor"];
    private static readonly string[] LowStockQueryParameters = [.. QueryParameters, "storeId", "productId"];

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/v1/stores/{storeId:guid}/inventory", ListAsync)
            .WithTags("Inventory").WithSummary("List a store's inventory")
            .WithDescription($"""
                Lists recorded balances, including inactive products. Use `sku` for an exact SKU or `search` for a case-insensitive
                literal substring of a SKU or product name. Sort by `sku`, `-sku`, `name`, or `-name` (default `sku`).
                Use `limit` from 1 to {MaxPageSize} (default {DefaultPageSize}) and repeat the same options with `nextCursor`.
                """)
            .RequireAuthorization(AccessPolicies.StoreRead)
            .Produces<InventoryPage>().ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden);

        app.MapGet("/api/v1/inventory/low-stock", ListLowStockAsync)
            .WithTags("Inventory").WithSummary("List low-stock balances for a store")
            .WithDescription($"""
                Requires `storeId`. Lists recorded balances where on-hand minus reserved units is at or below the reorder threshold.
                A zero threshold matches zero available units. Optionally filter by `productId`, exact `sku`, or SKU/name `search`.
                Sort by `sku`, `-sku`, `name`, or `-name` (default `sku`). Use `limit` from 1 to {MaxPageSize} (default {DefaultPageSize})
                and repeat the same filters with `nextCursor`.
                """)
            .RequireAuthorization(AccessPolicies.Authenticated)
            .Produces<InventoryPage>().ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden);

        app.MapGet("/api/v1/inventory/replenishment", ListReplenishmentAsync)
            .WithTags("Inventory").WithSummary("Summarize replenishment needs for a store")
            .WithDescription("Lists balances with available stock below the reorder threshold and breaks down the shortfall into physical and reservation-driven quantities.")
            .RequireAuthorization(AccessPolicies.Authenticated)
            .Produces<ReplenishmentPage>().ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden);
    }

    private static Task<IResult> ListAsync([AsParameters] InventoryListRequest request, HttpContext http,
        InventoryService inventory, InventoryListCursor cursor, CancellationToken cancellationToken) =>
        ReadPageAsync(request, http, inventory, cursor, cancellationToken);

    private static Task<IResult> ListLowStockAsync([FromQuery] string? storeId, [FromQuery] string? productId,
        [AsParameters] InventoryListRequest request, HttpContext http, IAuthorizationService authorization, InventoryService inventory,
        InventoryListCursor cursor, CancellationToken cancellationToken) =>
        ReadScopedStockAsync(storeId, productId, request, http, authorization, inventory, cursor, cancellationToken, replenishment: false);

    private static Task<IResult> ListReplenishmentAsync([FromQuery] string? storeId, [FromQuery] string? productId,
        [AsParameters] InventoryListRequest request, HttpContext http, IAuthorizationService authorization, InventoryService inventory,
        InventoryListCursor cursor, CancellationToken cancellationToken) =>
        ReadScopedStockAsync(storeId, productId, request, http, authorization, inventory, cursor, cancellationToken, replenishment: true);

    private static async Task<IResult> ReadScopedStockAsync(string? storeId, string? productId, InventoryListRequest request,
        HttpContext http, IAuthorizationService authorization, InventoryService inventory, InventoryListCursor cursor,
        CancellationToken cancellationToken, bool replenishment)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!Guid.TryParse(storeId, out var store) || store == Guid.Empty)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["storeId"] = ["Supply a nonempty UUID."] });
        }

        var access = await authorization.AuthorizeAsync(http.User, new RequestedStores(http, [store]), AccessPolicies.StoreRead);
        if (!access.Succeeded)
        {
            return TypedResults.Forbid();
        }

        Guid? product = null;
        if (http.Request.Query.ContainsKey("productId"))
        {
            if (Guid.TryParse(productId, out var id) && id != Guid.Empty)
            {
                product = id;
            }
            else
            {
                return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["productId"] = ["Supply a nonempty UUID."] });
            }
        }

        return await ReadPageAsync(request, http, inventory, cursor, cancellationToken, lowStockOnly: true, productId: product,
            replenishment: replenishment);
    }

    private static async Task<IResult> ReadPageAsync(InventoryListRequest request, HttpContext http,
        InventoryService inventory, InventoryListCursor cursor, CancellationToken cancellationToken, bool lowStockOnly = false,
        Guid? productId = null, bool replenishment = false)
    {
        http.Response.Headers.CacheControl = "no-store";
        var query = http.Request.Query;
        var errors = new Dictionary<string, string[]>();
        var allowedParameters = lowStockOnly ? LowStockQueryParameters : QueryParameters;
        if (query.Keys.Any(parameter => !allowedParameters.Contains(parameter, StringComparer.OrdinalIgnoreCase)))
        {
            errors["query"] = [$"Use only these query parameters: {string.Join(", ", allowedParameters)}."];
        }

        string? sku = null;
        if (query.ContainsKey("sku"))
        {
            try
            {
                sku = Product.NormalizeSku(request.Sku ?? string.Empty);
            }
            catch (ArgumentException)
            {
                errors["sku"] = ["Supply a valid SKU."];
            }
        }

        var search = request.Search?.Trim();
        if (query.ContainsKey("search") && (search is null || search.Length is 0 or > Product.MaxNameLength || search.Any(char.IsControl)))
        {
            errors["search"] = [$"Supply 1 to {Product.MaxNameLength} characters without control characters."];
        }

        var sort = query.ContainsKey("sort") ? request.Sort : "sku";
        if (sort is not ("sku" or "-sku" or "name" or "-name"))
        {
            errors["sort"] = ["Use sku, -sku, name, or -name."];
        }

        var limit = DefaultPageSize;
        if (query.ContainsKey("limit") && (!int.TryParse(request.Limit, NumberStyles.None, CultureInfo.InvariantCulture, out limit) ||
                limit is < 1 or > MaxPageSize))
        {
            errors["limit"] = [$"Use an integer between 1 and {MaxPageSize}."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var options = new InventoryListOptions(sku, search, SortByName: sort is "name" or "-name",
            Descending: sort is "-sku" or "-name", limit, lowStockOnly, productId)
        { StrictlyBelowThreshold = replenishment };
        var scope = new InventoryListScope(ApplicationAuthorization.GetActorId(http), ApplicationAuthorization.GetStoreId(http), options);
        ProductListPosition? after = null;
        if (query.ContainsKey("cursor"))
        {
            after = cursor.Decode(request.Cursor ?? string.Empty, scope);
            if (after is null)
            {
                return InventoryProblems.InvalidCursor();
            }
        }

        var items = await inventory.ListStockAsync(scope.StoreId, options, after, cancellationToken);
        string? nextCursor = null;
        if (items.Count > limit)
        {
            items.RemoveAt(limit);
            var last = items[^1];
            nextCursor = cursor.Encode(scope, new ProductListPosition(options.SortByName ? last.Name : last.Sku, last.ProductId));
        }

        return replenishment
            ? TypedResults.Ok(new ReplenishmentPage(items.Select(item => new ReplenishmentItem(item.StoreId, item.ProductId,
                item.Sku, item.Name, item.IsActive, item.OnHand, item.Reserved, item.Available, item.ReorderThreshold)).ToArray(), nextCursor))
            : TypedResults.Ok(new InventoryPage(items, nextCursor));
    }

    private sealed class InventoryListRequest
    {
        [FromQuery(Name = "sku")]
        public string? Sku { get; init; }

        [FromQuery(Name = "search")]
        public string? Search { get; init; }

        [FromQuery(Name = "sort")]
        public string? Sort { get; init; }

        [FromQuery(Name = "limit")]
        public string? Limit { get; init; }

        [FromQuery(Name = "cursor")]
        public string? Cursor { get; init; }
    }

    private sealed record InventoryPage(IReadOnlyList<InventoryListItem> Items, string? NextCursor);

    private sealed record ReplenishmentPage(IReadOnlyList<ReplenishmentItem> Items, string? NextCursor);

    private sealed record ReplenishmentItem(Guid StoreId, Guid ProductId, string Sku, string Name, bool IsActive,
        int OnHand, int Reserved, int Available, int ReorderThreshold)
    {
        public int AvailableShortfall => Math.Max(0, ReorderThreshold - Available);
        public int PhysicalShortfall => Math.Max(0, ReorderThreshold - OnHand);
        public int ReservationShortfall => AvailableShortfall - PhysicalShortfall;
        public int SuggestedReplenishment => PhysicalShortfall;
    }
}
