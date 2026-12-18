using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RetailFlow.Api.Authentication;
using RetailFlow.Api.Http;
using RetailFlow.Infrastructure.Persistence;

namespace RetailFlow.Api.Analytics;

internal static class SalesAnalyticsEndpoints
{
    private static readonly string[] QueryParameters = ["storeIds", "from", "to"];
    private static readonly string[] DailyQueryParameters = [.. QueryParameters, "includeEmpty"];
    private const int MaximumDailyRange = 366;

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/v1/analytics/sales", GetAsync)
            .WithName("GetSalesAnalytics").WithTags("Analytics")
            .WithSummary("Get confirmed sales across selected stores")
            .WithDescription("Supply a comma-separated list in storeIds. From is inclusive and to is exclusive on the UTC confirmation timestamp.")
            .RequireAuthorization(AccessPolicies.Authenticated)
            .Produces<ConfirmedSalesTotals>().ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden);

        app.MapGet("/api/v1/analytics/operations", GetOperationsAsync)
            .WithName("GetDashboardOperations").WithTags("Analytics")
            .WithSummary("Read current stock holds and a low-stock preview across selected stores")
            .RequireAuthorization(AccessPolicies.Authenticated)
            .Produces<DashboardOperations>().ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden);

        app.MapGet("/api/v1/analytics/top-products", GetTopProductsAsync)
            .WithName("GetTopProducts").WithTags("Analytics")
            .WithSummary("Rank products by confirmed units sold across selected stores")
            .WithDescription("Use the same storeIds and UTC confirmation window as sales. Limit is 1 to 100 and defaults to 10. Ties use sales descending, then product ID ascending.")
            .RequireAuthorization(AccessPolicies.Authenticated)
            .Produces<ProductSalesTotals[]>().ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden);

        app.MapGet("/api/v1/analytics/daily-orders", GetDailyOrdersAsync)
            .WithName("GetDailyOrders").WithTags("Analytics")
            .WithSummary("Count orders by UTC creation date and current status")
            .WithDescription("Use YYYY-MM-DD dates. From is inclusive and to is exclusive. Set includeEmpty=true to return zero-filled dates.")
            .RequireAuthorization(AccessPolicies.Authenticated)
            .Produces<DailyOrderCounts[]>().ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden);

        app.MapGet("/api/v1/analytics/daily-sales", GetDailySalesAsync)
            .WithName("GetDailySales").WithTags("Analytics")
            .WithSummary("Aggregate confirmed sales by UTC confirmation date")
            .WithDescription("Use YYYY-MM-DD dates. From is inclusive and to is exclusive. Set includeEmpty=true to return zero-filled dates.")
            .RequireAuthorization(AccessPolicies.Authenticated)
            .Produces<DailySalesTotals[]>().ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden);
    }

    private static async Task<IResult> GetOperationsAsync([FromQuery] string? storeIds, HttpContext http,
        IAuthorizationService authorization, SalesAnalyticsQueries analytics, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var errors = new Dictionary<string, string[]>();
        var scope = ReadStoreIds(storeIds, errors);
        if (http.Request.Query["storeIds"].Count > 1)
        {
            errors["storeIds"] = ["Supply storeIds once."];
        }
        if (http.Request.Query.Keys.Any(key => !string.Equals(key, "storeIds", StringComparison.OrdinalIgnoreCase)))
        {
            errors["query"] = ["Use only storeIds."];
        }
        if (errors.Count != 0)
        {
            return TypedResults.ValidationProblem(errors);
        }
        if (!(await authorization.AuthorizeAsync(http.User, new RequestedStores(http, scope), AccessPolicies.StoreRead)).Succeeded)
        {
            return TypedResults.Forbid();
        }

        return TypedResults.Ok(await analytics.GetDashboardOperationsAsync(ApplicationAuthorization.GetStoreIds(http), ct));
    }

    private static async Task<IResult> GetDailyOrdersAsync([AsParameters] SalesRequest request, [FromQuery] string? includeEmpty,
        HttpContext http, IAuthorizationService authorization, SalesAnalyticsQueries sales, CancellationToken ct) =>
        await GetDailyAsync(request, includeEmpty, http, authorization, sales, confirmedSales: false, ct);

    private static async Task<IResult> GetDailySalesAsync([AsParameters] SalesRequest request, [FromQuery] string? includeEmpty,
        HttpContext http, IAuthorizationService authorization, SalesAnalyticsQueries sales, CancellationToken ct) =>
        await GetDailyAsync(request, includeEmpty, http, authorization, sales, confirmedSales: true, ct);

    private static async Task<IResult> GetDailyAsync(SalesRequest request, string? includeEmpty,
        HttpContext http, IAuthorizationService authorization, SalesAnalyticsQueries sales, bool confirmedSales, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var errors = new Dictionary<string, string[]>();
        var query = http.Request.Query;
        if (query.Keys.Any(key => !DailyQueryParameters.Contains(key, StringComparer.OrdinalIgnoreCase)))
        {
            errors["query"] = ["Use only storeIds, from, to, and includeEmpty."];
        }

        var storeIds = ReadStoreIds(request.StoreIds, errors);
        var from = ReadDate(request.From, "from", errors);
        var to = ReadDate(request.To, "to", errors);
        if (from is { } start && to is { } end && end.DayNumber - start.DayNumber is < 1 or > MaximumDailyRange)
        {
            errors["to"] = [$"Supply an end date between 1 and {MaximumDailyRange} days after from."];
        }

        var fillEmptyDays = false;
        if (query.ContainsKey("includeEmpty") && !bool.TryParse(includeEmpty, out fillEmptyDays))
        {
            errors["includeEmpty"] = ["Use true or false."];
        }

        if (errors.Count != 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        if (!(await authorization.AuthorizeAsync(http.User, new RequestedStores(http, storeIds), AccessPolicies.StoreRead)).Succeeded)
        {
            return TypedResults.Forbid();
        }

        var scope = ApplicationAuthorization.GetStoreIds(http);
        return confirmedSales
            ? TypedResults.Ok(await sales.GetDailySalesAsync(scope, from!.Value, to!.Value, fillEmptyDays, ct))
            : TypedResults.Ok(await sales.GetDailyOrdersAsync(scope, from!.Value, to!.Value, fillEmptyDays, ct));
    }

    private static async Task<IResult> GetAsync([AsParameters] SalesRequest request, HttpContext http,
        IAuthorizationService authorization, SalesAnalyticsQueries sales, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var errors = new Dictionary<string, string[]>();
        var (storeIds, from, to) = ReadScope(request, http.Request.Query, errors);
        if (errors.Count != 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        if (!(await authorization.AuthorizeAsync(http.User, new RequestedStores(http, storeIds), AccessPolicies.StoreRead)).Succeeded)
        {
            return TypedResults.Forbid();
        }

        return TypedResults.Ok(await sales.GetConfirmedSalesAsync(ApplicationAuthorization.GetStoreIds(http),
            from!.Value, to!.Value, ct));
    }

    private static async Task<IResult> GetTopProductsAsync([AsParameters] SalesRequest request, [FromQuery] string? limit,
        HttpContext http, IAuthorizationService authorization, SalesAnalyticsQueries sales, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var errors = new Dictionary<string, string[]>();
        var query = http.Request.Query;
        var (storeIds, from, to) = ReadScope(request, query, errors, allowLimit: true);
        var take = 10;
        if (query.ContainsKey("limit") && (!int.TryParse(limit, NumberStyles.None, CultureInfo.InvariantCulture, out take) ||
            take is < 1 or > 100))
        {
            errors["limit"] = ["Use an integer between 1 and 100."];
        }

        if (errors.Count != 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        if (!(await authorization.AuthorizeAsync(http.User, new RequestedStores(http, storeIds), AccessPolicies.StoreRead)).Succeeded)
        {
            return TypedResults.Forbid();
        }

        return TypedResults.Ok(await sales.GetTopProductsAsync(ApplicationAuthorization.GetStoreIds(http),
            from!.Value, to!.Value, take, ct));
    }

    private static (Guid[] StoreIds, DateTime? From, DateTime? To) ReadScope(SalesRequest request, IQueryCollection query,
        Dictionary<string, string[]> errors, bool allowLimit = false)
    {
        var allowed = allowLimit ? [.. QueryParameters, "limit"] : QueryParameters;
        if (query.Keys.Any(key => !allowed.Contains(key, StringComparer.OrdinalIgnoreCase)))
        {
            errors["query"] = [allowLimit ? "Use only storeIds, from, to, and limit." : "Use only storeIds, from, and to."];
        }

        var storeIds = ReadStoreIds(request.StoreIds, errors);
        var from = ReadRequiredUtc(request.From, "from", query, errors);
        var to = ReadRequiredUtc(request.To, "to", query, errors);
        if (from >= to)
        {
            errors["to"] = ["Supply a timestamp later than from."];
        }

        return (storeIds, from, to);
    }

    private static Guid[] ReadStoreIds(string? value, Dictionary<string, string[]> errors)
    {
        var storeIds = value?.Split(',').Select(part => Guid.TryParse(part, out var id) ? id : Guid.Empty).ToArray() ?? [];
        if (storeIds.Length is < 1 or > 100 || storeIds.Contains(Guid.Empty) || storeIds.Distinct().Count() != storeIds.Length)
        {
            errors["storeIds"] = ["Supply between 1 and 100 distinct, nonempty store IDs."];
        }

        return storeIds;
    }

    private static DateOnly? ReadDate(string? value, string field, Dictionary<string, string[]> errors)
    {
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return date;
        }

        errors[field] = ["Supply a date in YYYY-MM-DD format."];
        return null;
    }

    private static DateTime? ReadRequiredUtc(string? value, string field, IQueryCollection query, Dictionary<string, string[]> errors)
    {
        if (query[field].Count != 1)
        {
            errors[field] = ["Supply exactly one UTC timestamp."];
            return null;
        }

        return QueryTimestamp.ReadUtc(value, field, query, errors);
    }

    private sealed class SalesRequest
    {
        [FromQuery(Name = "storeIds")]
        public string? StoreIds { get; init; }

        [FromQuery(Name = "from")]
        public string? From { get; init; }

        [FromQuery(Name = "to")]
        public string? To { get; init; }
    }
}
