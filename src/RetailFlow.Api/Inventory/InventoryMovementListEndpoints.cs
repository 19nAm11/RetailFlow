using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using RetailFlow.Api.Authentication;
using RetailFlow.Api.Http;
using RetailFlow.Application.Inventory;
using RetailFlow.Domain.Inventory;

namespace RetailFlow.Api.Inventory;

internal sealed record MovementHistoryScope(Guid ActorId, Guid StoreId, MovementHistoryOptions Options);

internal sealed class MovementHistoryCursor(IDataProtectionProvider provider)
    : ListCursor<MovementHistoryScope, MovementHistoryPosition>(provider, "RetailFlow.Api.InventoryMovementList.v1");

internal static partial class InventoryEndpoints
{
    private static readonly string[] MovementQueryParameters =
        ["storeId", "productId", "orderId", "kind", "occurredFrom", "occurredBefore", "sort", "limit", "cursor"];

    private static void MapMovementHistory(WebApplication app) => app.MapGet("/api/v1/inventory/movements", ListMovementsAsync)
        .WithTags("Inventory").WithSummary("List inventory audit movements for a store")
        .WithDescription("""
            Supply storeId for a store where you can read inventory audit history. Filter by productId, orderId, kind,
            and UTC occurredFrom (inclusive) or occurredBefore (exclusive). Sort by occurredAt or -occurredAt (default).
            Use limit from 1 to 100 (default 25) and repeat the same filters with the returned nextCursor.
            """)
        .RequireAuthorization(AccessPolicies.Authenticated)
        .Produces<MovementHistoryPage>().ProducesValidationProblem()
        .ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden);

    private static async Task<IResult> ListMovementsAsync([AsParameters] MovementHistoryRequest request, HttpContext http,
        IAuthorizationService authorization, InventoryService inventory, MovementHistoryCursor cursor, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var query = http.Request.Query;
        var errors = new Dictionary<string, string[]>();
        var storeId = ReadMovementId(request.StoreId, "storeId", errors, required: true);
        if (storeId is null)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var access = await authorization.AuthorizeAsync(http.User, new RequestedStores(http, [storeId.Value]), AccessPolicies.InventoryAuditRead);
        if (!access.Succeeded)
        {
            return TypedResults.Forbid();
        }

        if (query.Keys.Any(parameter => !MovementQueryParameters.Contains(parameter, StringComparer.OrdinalIgnoreCase)))
        {
            errors["query"] = ["Use only storeId, productId, orderId, kind, occurredFrom, occurredBefore, sort, limit, and cursor."];
        }

        var productId = ReadMovementId(request.ProductId, "productId", errors, query.ContainsKey("productId"));
        var orderId = ReadMovementId(request.OrderId, "orderId", errors, query.ContainsKey("orderId"));
        var from = QueryTimestamp.ReadUtc(request.OccurredFrom, "occurredFrom", query, errors);
        var before = QueryTimestamp.ReadUtc(request.OccurredBefore, "occurredBefore", query, errors);
        if (from >= before)
        {
            errors["occurredBefore"] = ["Supply a timestamp later than occurredFrom."];
        }

        (InventoryMovementKind Kind, bool? ByWorker)? kind = request.Kind switch
        {
            "receipt" => (InventoryMovementKind.Receipt, null),
            "correction" => (InventoryMovementKind.Correction, null),
            "reserve" => (InventoryMovementKind.Reserve, null),
            "confirm" => (InventoryMovementKind.Confirm, null),
            "cancel" => (InventoryMovementKind.Release, false),
            "expire" => (InventoryMovementKind.Release, true),
            _ => null
        };
        if (query.ContainsKey("kind") && kind is null)
        {
            errors["kind"] = ["Use receipt, correction, reserve, confirm, cancel, or expire."];
        }

        var sort = query.ContainsKey("sort") ? request.Sort : "-occurredAt";
        if (sort is not ("occurredAt" or "-occurredAt"))
        {
            errors["sort"] = ["Use occurredAt or -occurredAt."];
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

        var options = new MovementHistoryOptions(productId, orderId, kind?.Kind, kind?.ByWorker, from, before, sort == "-occurredAt", limit);
        var scope = new MovementHistoryScope(ApplicationAuthorization.GetActorId(http), ApplicationAuthorization.GetStoreId(http), options);
        MovementHistoryPosition? after = null;
        if (query.ContainsKey("cursor"))
        {
            after = cursor.Decode(request.Cursor ?? string.Empty, scope);
            if (after is null)
            {
                return InventoryProblems.InvalidCursor();
            }
        }

        var rows = await inventory.ListMovementsAsync(scope.StoreId, options, after, cancellationToken);
        string? nextCursor = null;
        if (rows.Count > limit)
        {
            rows.RemoveAt(limit);
            var last = rows[^1].Movement;
            nextCursor = cursor.Encode(scope, new MovementHistoryPosition(last.OccurredAtUtc, last.Id));
        }

        var items = rows.Select(row => MovementResponse.From(row.Movement, row.Sku)).ToArray();
        return TypedResults.Ok(new MovementHistoryPage(items, nextCursor));
    }

    private static Guid? ReadMovementId(string? value, string field, Dictionary<string, string[]> errors, bool required)
    {
        if (!required)
        {
            return null;
        }

        if (Guid.TryParse(value, out var id) && id != Guid.Empty)
        {
            return id;
        }

        errors[field] = ["Supply a nonempty UUID."];
        return null;
    }

    private sealed class MovementHistoryRequest
    {
        [FromQuery(Name = "storeId")]
        public string? StoreId { get; init; }

        [FromQuery(Name = "productId")]
        public string? ProductId { get; init; }

        [FromQuery(Name = "orderId")]
        public string? OrderId { get; init; }

        [FromQuery(Name = "kind")]
        public string? Kind { get; init; }

        [FromQuery(Name = "occurredFrom")]
        public string? OccurredFrom { get; init; }

        [FromQuery(Name = "occurredBefore")]
        public string? OccurredBefore { get; init; }

        [FromQuery(Name = "sort")]
        public string? Sort { get; init; }

        [FromQuery(Name = "limit")]
        public string? Limit { get; init; }

        [FromQuery(Name = "cursor")]
        public string? Cursor { get; init; }
    }

    private sealed record MovementHistoryPage(IReadOnlyList<MovementResponse> Items, string? NextCursor);
}
