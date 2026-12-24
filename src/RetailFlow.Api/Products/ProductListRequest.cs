using Microsoft.AspNetCore.Mvc;
using RetailFlow.Api.Http;
using RetailFlow.Application.Catalog;
using RetailFlow.Domain.Catalog;

namespace RetailFlow.Api.Products;

internal sealed class ProductListRequest
{
    private static readonly string[] Parameters = ["search", "isActive", "sort", "limit", "cursor"];
    private static readonly string[] StoreParameters = [.. Parameters, "sku"];

    [FromQuery(Name = "search")]
    public string? Search { get; init; }

    [FromQuery(Name = "isActive")]
    public string? IsActive { get; init; }

    [FromQuery(Name = "sort")]
    public string? Sort { get; init; }

    [FromQuery(Name = "limit")]
    public string? Limit { get; init; }

    [FromQuery(Name = "cursor")]
    public string? Cursor { get; init; }

    internal ProductListOptions ReadOptions(IQueryCollection query, Dictionary<string, string[]> errors, bool allowExactSku = false,
        string? exactSku = null)
    {
        var allowed = allowExactSku ? StoreParameters : Parameters;
        if (query.Keys.Any(parameter => !allowed.Contains(parameter, StringComparer.OrdinalIgnoreCase)))
        {
            errors["query"] = [$"Use only {string.Join(", ", allowed)}."];
        }

        var search = Search?.Trim();
        if (query.ContainsKey("search") && (search is null || search.Length is 0 or > Product.MaxNameLength || search.Any(char.IsControl)))
        {
            errors["search"] = [$"Supply 1 to {Product.MaxNameLength} characters without control characters."];
        }

        bool? isActive = null;
        if (query.ContainsKey("isActive"))
        {
            if (QueryValues.TryReadBoolean(IsActive, out var active))
            {
                isActive = active;
            }
            else
            {
                errors["isActive"] = ["Use true or false."];
            }
        }

        var sort = query.ContainsKey("sort") ? Sort : "sku";
        if (sort is not ("sku" or "-sku" or "name" or "-name"))
        {
            errors["sort"] = ["Use sku, -sku, name, or -name."];
        }

        var limit = QueryValues.ReadLimit(query, Limit, errors);

        string? sku = null;
        if (allowExactSku && query.ContainsKey("sku"))
        {
            try
            {
                sku = Product.NormalizeSku(exactSku ?? string.Empty);
            }
            catch (ArgumentException)
            {
                errors["sku"] = ["Supply a valid SKU."];
            }
        }

        return new ProductListOptions(search, isActive, SortByName: sort is "name" or "-name",
            Descending: sort is "-sku" or "-name", limit, sku);
    }

    internal static ProductListPosition Position(ProductListOptions options, ProductListItem item) =>
        new(options.SortByName ? item.Name : item.Sku, item.Id);
}
