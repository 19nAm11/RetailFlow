using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using RetailFlow.Api.Authentication;
using RetailFlow.Api.Http;
using RetailFlow.Application.Catalog;

namespace RetailFlow.Api.Products;

internal sealed record StoreCatalogScope(Guid ActorId, Guid StoreId, string? Sku, bool Descending, int Limit,
    string? Search = null, bool? IsActive = null, bool SortByName = false);

internal sealed class StoreCatalogCursor(IDataProtectionProvider provider)
    : ListCursor<StoreCatalogScope, ProductListPosition>(provider, "RetailFlow.Api.StoreCatalog.v1");

internal static class StoreCatalogEndpoints
{
    public static void MapRetailFlowStoreCatalog(this WebApplication app)
    {
        var products = app.MapGroup("/api/v1/stores/{storeId:guid}/products").WithTags("Stores").RequireAuthorization(AccessPolicies.StoreRead);
        products.MapGet("", ListAsync).Produces<StoreCatalogPage>().ProducesValidationProblem()
            .WithSummary("List products through an authorized store")
            .WithDescription("Reads the shared catalog with optional exact SKU, text search, active status, SKU or name sorting, and cursor pagination.")
            .ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden);
        products.MapGet("/{productId:guid}", GetAsync).Produces<StoreProductSummary>().ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> ListAsync([AsParameters] ProductListRequest request, [FromQuery] string? sku, HttpContext http, IProductCatalog catalog,
        StoreCatalogCursor cursor, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var query = http.Request.Query;
        var errors = new Dictionary<string, string[]>();
        var options = request.ReadOptions(query, errors, allowExactSku: true, exactSku: sku);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var scope = new StoreCatalogScope(ApplicationAuthorization.GetActorId(http), ApplicationAuthorization.GetStoreId(http),
            options.ExactSku, options.Descending, options.Limit, options.Search, options.IsActive, options.SortByName);
        ProductListPosition? after = null;
        if (query.ContainsKey("cursor"))
        {
            after = cursor.Decode(request.Cursor ?? string.Empty, scope);
            if (after is null)
            {
                return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid cursor",
                    detail: "Use a valid cursor from a previous page with the same store and query options.",
                    extensions: new Dictionary<string, object?> { ["code"] = "invalid-cursor" });
            }
        }

        var products = await catalog.ListAsync(options, after, cancellationToken);
        string? nextCursor = null;
        if (products.Count > options.Limit)
        {
            products.RemoveAt(options.Limit);
            nextCursor = cursor.Encode(scope, ProductListRequest.Position(options, products[^1]));
        }

        return TypedResults.Ok(new StoreCatalogPage(products, nextCursor));
    }

    private static async Task<IResult> GetAsync(Guid productId, HttpContext http, IProductCatalog catalog, StoreProductCache cache,
        CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var product = await cache.GetAsync(productId, catalog, cancellationToken);
        return product is null ? TypedResults.NotFound() : TypedResults.Ok(product);
    }

    private sealed record StoreCatalogPage(IReadOnlyList<ProductListItem> Items, string? NextCursor);
}
