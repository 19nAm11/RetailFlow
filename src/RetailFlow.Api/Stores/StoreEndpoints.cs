using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RetailFlow.Api.Authentication;
using RetailFlow.Api.Http;
using RetailFlow.Api.Orders;
using RetailFlow.Application.Orders;
using RetailFlow.Application.Stores;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Persistence;

namespace RetailFlow.Api.Stores;

internal static class StoreEndpoints
{
    private const string GetStoreRoute = "GetStore";
    private const int DefaultPageSize = 25;
    private const int MaxPageSize = 100;
    private static readonly string[] ListQueryParameters = ["limit", "sort", "code", "search", "isActive", "cursor"];

    public static void MapRetailFlowStores(this WebApplication app)
    {
        app.MapGet("/api/v1/stores", ListStoresAsync).WithTags("Stores").RequireAuthorization(AccessPolicies.Authenticated)
            .Produces<StorePage>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden);
        app.MapPost("/api/v1/stores", CreateStoreAsync).WithTags("Stores").RequireAuthorization(AccessPolicies.AdminOnly)
            .Produces<StoreWriteResponse>(StatusCodes.Status201Created).ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status415UnsupportedMediaType);

        app.MapGet("/api/v1/stores/{storeId:guid}", GetStoreAsync).WithTags("Stores").WithName(GetStoreRoute)
            .RequireAuthorization(AccessPolicies.Authenticated).Produces<StoreDetails>()
            .ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status404NotFound);
        app.MapPatch("/api/v1/stores/{storeId:guid}", UpdateStoreAsync).WithTags("Stores").RequireAuthorization(AccessPolicies.AdminOnly)
            .Produces<StoreWriteResponse>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status415UnsupportedMediaType);
        var stores = app.MapGroup("/api/v1/stores/{storeId:guid}").WithTags("Stores").RequireAuthorization(AccessPolicies.StoreRead);
        stores.MapGet("/orders/{orderId:guid}", GetOrderAsync).WithName(OrderEndpoints.GetOrderRoute)
            .Produces<OrderDetails>().ProducesProblem(StatusCodes.Status404NotFound);

        app.MapPost("/api/v1/analytics/orders/summary", GetOrderSummariesAsync)
            .WithTags("Analytics").RequireAuthorization(AccessPolicies.Authenticated)
            .Produces<StoreOrderSummary[]>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status403Forbidden);
    }

    private static async Task<IResult> ListStoresAsync([AsParameters] StoreListRequest request, HttpContext http, StoreReadQueries reads,
        StoreListCursor cursor, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var errors = new Dictionary<string, string[]>();
        var limit = DefaultPageSize;
        if (http.Request.Query.ContainsKey("limit") && (!int.TryParse(request.Limit, NumberStyles.None, CultureInfo.InvariantCulture,
                out limit) || limit is < 1 or > MaxPageSize))
        {
            errors["limit"] = [$"Use an integer between 1 and {MaxPageSize}."];
        }

        var sort = http.Request.Query.ContainsKey("sort") ? request.Sort : "code";
        if (sort is not ("code" or "-code"))
        {
            errors["sort"] = ["Use code or -code."];
        }

        string? code = null;
        if (http.Request.Query.ContainsKey("code"))
        {
            try
            {
                code = Store.NormalizeCode(request.Code ?? string.Empty);
            }
            catch (ArgumentException)
            {
                errors["code"] = ["Supply a valid store code."];
            }
        }

        var search = request.Search?.Trim();
        if (http.Request.Query.ContainsKey("search") &&
            (search is null || search.Length is 0 or > Store.MaxNameLength || search.Any(char.IsControl)))
        {
            errors["search"] = [$"Supply 1 to {Store.MaxNameLength} characters without control characters."];
        }

        bool? isActive = null;
        if (http.Request.Query.ContainsKey("isActive"))
        {
            if (bool.TryParse(request.IsActive, out var active))
            {
                isActive = active;
            }
            else
            {
                errors["isActive"] = ["Use true or false."];
            }
        }

        if (http.Request.Query.Keys.Any(parameter => !ListQueryParameters.Contains(parameter, StringComparer.OrdinalIgnoreCase)))
        {
            errors["query"] = ["Use only limit, sort, code, search, isActive, and cursor."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var actor = ApplicationAuthorization.GetAccess(http);
        var scope = new StoreListScope(actor.UserId, actor.CanAdminister, code, sort == "-code", limit, search, isActive);
        StorePagePosition? after = null;
        if (http.Request.Query.ContainsKey("cursor"))
        {
            after = cursor.Decode(request.Cursor ?? string.Empty, scope);
            if (after is null)
            {
                return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid cursor",
                    detail: "Use a valid cursor from a previous page with the same query options.",
                    extensions: new Dictionary<string, object?> { ["code"] = "invalid-cursor" });
            }
        }

        var stores = await reads.ListStoresAsync(actor, new StoreDirectoryFilter(code, search, isActive),
            scope.Descending, after, limit, cancellationToken);
        string? nextCursor = null;
        if (stores.Count > limit)
        {
            stores.RemoveAt(limit);
            nextCursor = cursor.Encode(scope, new StorePagePosition(stores[^1].Code, stores[^1].Id));
        }

        return TypedResults.Ok(new StorePage(stores, nextCursor));
    }

    private static async Task<IResult> CreateStoreAsync(CreateStoreRequest request, HttpContext http, CreateStore createStore,
        ILogger<CreateStore> logger, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var result = await createStore.ExecuteAsync(new CreateStoreCommand(request.Code, request.Name, request.City, request.CountryCode,
            request.Region), cancellationToken);

        switch (result)
        {
            case CreateStoreResult.Created(var store):
                logger.LogInformation("Store {StoreId} with code {StoreCode} created by {ActorUserId}.",
                    store.Id, store.Code, ApplicationAuthorization.GetActorId(http));
                return TypedResults.CreatedAtRoute(StoreWriteResponse.From(store), GetStoreRoute, new { storeId = store.Id });
            case CreateStoreResult.Invalid(var field, var message):
                return TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });
            case CreateStoreResult.DuplicateCode:
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Store code already in use",
                    detail: "A store with this code already exists.", extensions: new Dictionary<string, object?> { ["code"] = "store-code-conflict" });
            default:
                throw new InvalidOperationException("Unexpected store creation result.");
        }
    }

    private static async Task<IResult> UpdateStoreAsync(Guid storeId, UpdateStoreRequest request, HttpContext http,
        UpdateStore updateStore, ILogger<UpdateStore> logger, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (request.Name is null && request.City is null && request.CountryCode is null && !request.HasRegion && !request.HasIsActive)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["body"] = ["Supply at least one editable field."] });
        }

        var result = await updateStore.ExecuteAsync(new UpdateStoreCommand(storeId, request.Name, request.City, request.CountryCode,
            request.Region, request.HasRegion, request.HasIsActive ? request.IsActive : null), cancellationToken);

        switch (result)
        {
            case UpdateStoreResult.Success(var store, var changed):
                if (changed)
                {
                    logger.LogInformation("Store {StoreId} updated by {ActorUserId}. Active: {IsActive}.",
                        store.Id, ApplicationAuthorization.GetActorId(http), store.IsActive);
                }

                return TypedResults.Ok(StoreWriteResponse.From(store));
            case UpdateStoreResult.Invalid(var field, var message):
                return TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });
            case UpdateStoreResult.Missing:
                return TypedResults.NotFound();
            case UpdateStoreResult.Conflict:
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Store update conflict",
                    detail: "The store changed during the update. Read its current state before retrying.",
                    extensions: new Dictionary<string, object?> { ["code"] = "store-update-conflict" });
            default:
                throw new InvalidOperationException("Unexpected store update result.");
        }
    }

    private static async Task<IResult> GetStoreAsync(Guid storeId, HttpContext http, StoreReadQueries reads,
        CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var actor = ApplicationAuthorization.GetAccess(http);
        var store = await reads.GetStoreAsync(actor, storeId, cancellationToken);
        if (store is not null)
        {
            return TypedResults.Ok(store);
        }

        return actor.CanAdminister ? TypedResults.NotFound() : TypedResults.Forbid();
    }

    private static async Task<IResult> GetOrderAsync(Guid orderId, HttpContext http, StoreReadQueries reads,
        CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var order = await reads.GetOrderAsync(ApplicationAuthorization.GetStoreId(http), orderId, cancellationToken);
        return order is null ? TypedResults.NotFound() : TypedResults.Ok(order);
    }

    private static async Task<IResult> GetOrderSummariesAsync(OrderSummaryRequest request, HttpContext http,
        IAuthorizationService authorization, StoreReadQueries reads, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var errors = new Dictionary<string, string[]>();
        if (request.StoreIds is not { Length: >= 1 and <= 100 } || request.StoreIds.Contains(Guid.Empty) ||
            request.StoreIds.Distinct().Count() != request.StoreIds.Length)
        {
            errors["storeIds"] = ["Supply between 1 and 100 distinct, nonempty store IDs."];
        }

        var fromIsUtc = QueryTimestamp.TryReadUtc(request.From, out var from);
        var toIsUtc = QueryTimestamp.TryReadUtc(request.To, out var to);
        if (!fromIsUtc || !toIsUtc || from >= to)
        {
            errors["from"] = ["Supply UTC timestamps with seconds and up to six fractional digits, with the start before the end."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var access = await authorization.AuthorizeAsync(http.User, new RequestedStores(http, request.StoreIds), AccessPolicies.StoreRead);
        if (!access.Succeeded)
        {
            return TypedResults.Forbid();
        }

        return TypedResults.Ok(await reads.GetOrderSummariesAsync(ApplicationAuthorization.GetStoreIds(http),
            from.UtcDateTime, to.UtcDateTime, cancellationToken));
    }

    private sealed record OrderSummaryRequest(Guid[] StoreIds, string From, string To);

    private sealed class StoreListRequest
    {
        [FromQuery(Name = "limit")]
        public string? Limit { get; init; }

        [FromQuery(Name = "sort")]
        public string? Sort { get; init; }

        [FromQuery(Name = "code")]
        public string? Code { get; init; }

        [FromQuery(Name = "search")]
        public string? Search { get; init; }

        [FromQuery(Name = "isActive")]
        public string? IsActive { get; init; }

        [FromQuery(Name = "cursor")]
        public string? Cursor { get; init; }
    }

    private sealed record StorePage(IReadOnlyList<StoreDetails> Items, string? NextCursor);

    private sealed record CreateStoreRequest(string Code, string Name, string City, string CountryCode, string? Region = null);

    private sealed class UpdateStoreRequest
    {
        [DisallowNull]
        public string? Name { get; init; }

        [DisallowNull]
        public string? City { get; init; }

        [DisallowNull]
        public string? CountryCode { get; init; }

        public string? Region
        {
            get;
            init
            {
                field = value;
                HasRegion = true;
            }
        }

        public bool IsActive
        {
            get;
            init
            {
                field = value;
                HasIsActive = true;
            }
        }

        internal bool HasRegion { get; private set; }
        internal bool HasIsActive { get; private set; }
    }

    private sealed record StoreWriteResponse(Guid Id, string Code, string Name, string City, string? Region, string CountryCode,
        bool IsActive, DateTime CreatedAt, DateTime UpdatedAt)
    {
        public static StoreWriteResponse From(Store store) => new(store.Id, store.Code, store.Name, store.City, store.Region,
            store.CountryCode, store.IsActive, store.CreatedAtUtc, store.UpdatedAtUtc);
    }
}
