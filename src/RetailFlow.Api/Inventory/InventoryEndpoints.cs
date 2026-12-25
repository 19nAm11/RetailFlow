using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using RetailFlow.Api.Authentication;
using RetailFlow.Api.Http;
using RetailFlow.Application.Inventory;
using RetailFlow.Domain.Inventory;
using RetailFlow.Infrastructure.Observability;

namespace RetailFlow.Api.Inventory;

internal static partial class InventoryEndpoints
{
    private const string MovementRoute = "GetInventoryMovement";

    public static void MapRetailFlowInventory(this WebApplication app)
    {
        InventoryListEndpoints.Map(app);
        MapMovementHistory(app);

        MapStockDetail(app, "/api/v1/inventory/{storeId:guid}/{productId:guid}").WithTags("Inventory");
        MapStockDetail(app, "/api/v1/stores/{storeId:guid}/inventory/{productId:guid}").WithTags("Stores");

        app.MapPatch("/api/v1/inventory/{storeId:guid}/{productId:guid}/reorder-threshold", SetReorderThresholdAsync)
            .WithTags("Inventory").WithSummary("Set the reorder threshold for a recorded balance")
            .RequireAuthorization(AccessPolicies.InventoryWrite)
            .Produces(StatusCodes.Status204NoContent).ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status415UnsupportedMediaType);

        app.MapPost("/api/v1/inventory/adjustments", AdjustAsync).WithTags("Inventory").WithSummary("Receive or correct stock")
            .WithDescription("Submit kind receipt with a positive integer quantityDelta and reason, or kind correction with a nonzero signed integer quantityDelta and reasonCode.")
            .RequireAuthorization(AccessPolicies.Authenticated)
            .Produces<MovementResponse>(StatusCodes.Status201Created).ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge).ProducesProblem(StatusCodes.Status415UnsupportedMediaType);

        app.MapGet("/api/v1/stores/{storeId:guid}/inventory-movements/{movementId:guid}", GetMovementAsync)
            .WithTags("Inventory").WithName(MovementRoute).RequireAuthorization(AccessPolicies.InventoryAuditRead)
            .Produces<MovementResponse>().ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> SetReorderThresholdAsync(Guid productId, ReorderThresholdRequest request, HttpContext http,
        InventoryService inventory, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (productId == Guid.Empty)
        {
            return TypedResults.NotFound();
        }

        var status = await inventory.SetReorderThresholdAsync(ApplicationAuthorization.GetStoreId(http), productId,
            request.ReorderThreshold, cancellationToken);
        return status switch
        {
            ReorderThresholdStatus.Applied => TypedResults.NoContent(),
            ReorderThresholdStatus.StoreUnavailable => TypedResults.Forbid(),
            ReorderThresholdStatus.BalanceNotFound => TypedResults.NotFound(),
            ReorderThresholdStatus.UpdateConflict => InventoryProblems.UpdateConflict(),
            ReorderThresholdStatus.InvalidThreshold => TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["reorderThreshold"] = ["Supply a nonnegative integer."]
            }),
            _ => throw new InvalidOperationException("Unexpected reorder threshold result.")
        };
    }

    private static RouteHandlerBuilder MapStockDetail(WebApplication app, string pattern) => app.MapGet(pattern, GetStockAsync)
        .WithMetadata(new IgnoredStoreHint())
        .WithSummary("Get stock for a store and product")
        .WithDescription("A known product without a recorded balance at this store returns zero quantities and a null updatedAt. An unknown product returns 404.")
        .RequireAuthorization(AccessPolicies.StoreRead)
        .Produces<InventoryDetails>().ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status404NotFound);

    private static async Task<IResult> GetStockAsync(Guid productId, HttpContext http, InventoryService inventory,
        CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (productId == Guid.Empty)
        {
            return TypedResults.NotFound();
        }

        var balance = await inventory.GetStockAsync(ApplicationAuthorization.GetStoreId(http), productId, cancellationToken);
        return balance is null ? TypedResults.NotFound() : TypedResults.Ok(balance);
    }

    private static async Task<IResult> AdjustAsync(AdjustmentRequest request, HttpContext http, IAuthorizationService authorization,
        InventoryService inventory, ILogger<InventoryService> logger, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (request.StoreId == Guid.Empty)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["storeId"] = ["Supply a nonempty store ID."] });
        }

        var access = await authorization.AuthorizeAsync(http.User, new RequestedStores(http, [request.StoreId]), AccessPolicies.InventoryWrite);
        if (!access.Succeeded)
        {
            return TypedResults.Forbid();
        }

        var errors = new Dictionary<string, string[]>();
        if (request.ProductId == Guid.Empty)
        {
            errors["productId"] = ["Supply a nonempty product ID."];
        }

        var receipt = request.Kind == "receipt";
        if (request.Kind is not ("receipt" or "correction"))
        {
            errors["kind"] = ["Use receipt or correction."];
        }
        else if (receipt && request.ReasonCode is not null)
        {
            errors["reasonCode"] = ["Use reason for a receipt."];
        }
        else if (!receipt && request.Reason is not null)
        {
            errors["reason"] = ["Use reasonCode for a correction."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var storeId = ApplicationAuthorization.GetStoreId(http);
        var command = new StockAdjustment(storeId, request.ProductId, ApplicationAuthorization.GetActorId(http),
            Guid.Parse(http.TraceIdentifier), request.QuantityDelta, receipt ? request.Reason : request.ReasonCode);
        var result = receipt ? await inventory.ReceiveStockAsync(command, cancellationToken)
            : await inventory.AdjustStockAsync(command, cancellationToken);
        if (result is { Status: StockAdjustmentStatus.Applied, Movement: { } applied })
        {
            logger.LogInformation((int)LogCode.InventoryAdjusted,
                "Movement {MovementId} for product {ProductId} at store {StoreId}", applied.Id, applied.ProductId, applied.StoreId);
        }
        return result switch
        {
            { Status: StockAdjustmentStatus.Applied, Movement: { } movement, Sku: { } sku } =>
                TypedResults.CreatedAtRoute(MovementResponse.From(movement, sku), MovementRoute, new { storeId, movementId = movement.Id }),
            { Status: StockAdjustmentStatus.InvalidQuantity } => TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["quantityDelta"] = [receipt ? "Supply a positive whole number of units." : "Supply a nonzero signed whole number of units."]
            }),
            { Status: StockAdjustmentStatus.InvalidReason } => TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                [receipt ? "reason" : "reasonCode"] = [receipt
                    ? $"Supply a receipt reason of 1 to {InventoryMovement.MaxReasonLength} characters without control characters."
                    : $"Supply a code of 1 to {InventoryService.MaxReasonCodeLength} characters starting with an uppercase ASCII letter and containing only uppercase ASCII letters, digits, or underscores."]
            }),
            { Status: StockAdjustmentStatus.StoreNotFound or StockAdjustmentStatus.StoreInactive } => TypedResults.Forbid(),
            { Status: StockAdjustmentStatus.ProductNotFound } => TypedResults.NotFound(),
            { Status: StockAdjustmentStatus.QuantityOverflow } => InventoryProblems.QuantityOverflow(),
            { Status: StockAdjustmentStatus.InsufficientAvailableStock } => InventoryProblems.InsufficientStock(),
            { Status: StockAdjustmentStatus.UpdateConflict } => InventoryProblems.UpdateConflict(),
            _ => throw new InvalidOperationException("Unexpected stock adjustment result.")
        };
    }

    private static async Task<IResult> GetMovementAsync(Guid movementId, HttpContext http, InventoryService inventory,
        CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var detail = await inventory.GetMovementAsync(ApplicationAuthorization.GetStoreId(http), movementId, cancellationToken);
        return detail is null ? TypedResults.NotFound() : TypedResults.Ok(MovementResponse.From(detail.Movement, detail.Sku));
    }

    private sealed record AdjustmentRequest(Guid StoreId, Guid ProductId, string Kind, int QuantityDelta,
        string? Reason = null, string? ReasonCode = null);

    private sealed record ReorderThresholdRequest(int ReorderThreshold);

    private sealed record MovementResponse(Guid Id, Guid StoreId, Guid ProductId, string Sku, Guid? OrderId, string Kind,
        MovementActor Actor, DateTime OccurredAt, Guid CorrelationId, string? Reason, string? ReasonCode,
        int OnHandDelta, int ReservedDelta, StockSnapshot Before, StockSnapshot After)
    {
        public static MovementResponse From(InventoryMovement movement, string sku)
        {
            var kind = movement.Kind == InventoryMovementKind.Release
                ? movement.WorkerName is null ? "cancel" : "expire"
                : movement.Kind.ToString().ToLowerInvariant();
            var actor = movement.ActorUserId is { } userId ? new MovementActor("user", userId) : new MovementActor("worker", Name: movement.WorkerName);
            var reasonCode = movement.Kind == InventoryMovementKind.Correction && InventoryService.IsValidReasonCode(movement.Reason)
                ? movement.Reason : null;
            return new MovementResponse(movement.Id, movement.StoreId, movement.ProductId, sku, movement.OrderId, kind,
                actor, movement.OccurredAtUtc, movement.CorrelationId, movement.Reason, reasonCode, movement.OnHandDelta, movement.ReservedDelta,
                new StockSnapshot(movement.OnHandBefore, movement.ReservedBefore), new StockSnapshot(movement.OnHandAfter, movement.ReservedAfter));
        }
    }

    private sealed record MovementActor(string Kind,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? UserId = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name = null);

    private sealed record StockSnapshot(int OnHand, int Reserved)
    {
        public int Available => OnHand - Reserved;
    }
}
