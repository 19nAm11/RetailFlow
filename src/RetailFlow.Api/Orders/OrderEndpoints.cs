using Microsoft.AspNetCore.Authorization;
using RetailFlow.Api.Authentication;
using RetailFlow.Api.Http;
using RetailFlow.Application.Orders;
using RetailFlow.Infrastructure.Observability;
using RetailFlow.Infrastructure.Persistence;

namespace RetailFlow.Api.Orders;

internal static class OrderEndpoints
{
    public const string GetOrderRoute = "GetOrder";

    public static void MapRetailFlowOrders(this WebApplication app)
    {
        OrderListEndpoints.Map(app);

        app.MapGet("/api/v1/orders/{id:guid}", GetAsync)
            .WithMetadata(new IgnoredStoreHint())
            .WithName("GetOrderById")
            .WithTags("Orders")
            .WithSummary("Get an order by ID")
            .WithDescription("Requires read access to the order's store. Returns the current status and the original item prices and quantities. " +
                "Unknown IDs and orders outside the caller's store scope return 404.")
            .RequireAuthorization(AccessPolicies.Authenticated)
            .Produces<OrderDetails>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        app.MapGet("/api/v1/orders/{id:guid}/events", GetEventsAsync)
            .WithMetadata(new IgnoredStoreHint())
            .WithName("GetOrderEvents")
            .WithTags("Orders")
            .WithSummary("Get the order's business event history")
            .WithDescription("Requires read access to the order's store. Returns committed transitions in sequence order.")
            .RequireAuthorization(AccessPolicies.Authenticated)
            .Produces<OrderEventHistory>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        app.MapPost("/api/v1/orders/{id:guid}/confirm", ConfirmAsync)
            .WithMetadata(new IgnoredStoreHint())
            .WithName("ConfirmOrder")
            .WithTags("Orders")
            .WithSummary("Confirm a reserved order")
            .WithDescription("Requires OrderWrite for the owning store. Confirmation consumes the order's reserved stock before its deadline. " +
                "Repeating a successful confirmation returns the existing order.")
            .RequireAuthorization(AccessPolicies.Authenticated)
            .Produces<OrderDetails>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        app.MapPost("/api/v1/orders/{id:guid}/cancel", CancelAsync)
            .WithMetadata(new IgnoredStoreHint())
            .WithName("CancelOrder")
            .WithTags("Orders")
            .WithSummary("Cancel a reserved order")
            .WithDescription("Requires OrderWrite for the owning store. Cancellation releases the order's reserved stock before its deadline. " +
                "Repeating a successful cancellation returns the existing order.")
            .RequireAuthorization(AccessPolicies.Authenticated)
            .Produces<OrderDetails>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        app.MapPost(CreateOrderRequest.Route, CreateAsync)
            .WithMetadata(RequestBudget.OrderCreation)
            .WithName("CreateOrder")
            .WithTags("Orders")
            .WithSummary("Create an order")
            .WithDescription("Requires OrderWrite for the store in the body. The server prices and reserves the order in one transaction. " +
                "An equivalent replay returns the current authorized representation of the original order.")
            .RequireAuthorization(AccessPolicies.Authenticated)
            .Produces<OrderDetails>(StatusCodes.Status201Created)
            .Produces<OrderDetails>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status415UnsupportedMediaType)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<IResult> GetAsync(Guid id, HttpContext http, StoreReadQueries reads, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var order = await reads.GetVisibleOrderAsync(ApplicationAuthorization.GetAccess(http), id, cancellationToken);
        return order is null ? TypedResults.NotFound() : TypedResults.Ok(order);
    }

    private static async Task<IResult> GetEventsAsync(Guid id, HttpContext http, StoreReadQueries reads, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var history = await reads.GetVisibleOrderEventsAsync(ApplicationAuthorization.GetAccess(http), id, cancellationToken);
        return history is null ? TypedResults.NotFound() : TypedResults.Ok(history);
    }

    private static Task<IResult> ConfirmAsync(Guid id, HttpContext http, IAuthorizationService authorization,
        PostgresOrderClosure closure, StoreReadQueries reads, ILogger<PostgresOrderClosure> logger, ApiMetrics metrics, CancellationToken cancellationToken) =>
        CloseAsync(id, http, authorization, closure, reads, logger, metrics, confirming: true, cancellationToken);

    private static Task<IResult> CancelAsync(Guid id, HttpContext http, IAuthorizationService authorization,
        PostgresOrderClosure closure, StoreReadQueries reads, ILogger<PostgresOrderClosure> logger, ApiMetrics metrics, CancellationToken cancellationToken) =>
        CloseAsync(id, http, authorization, closure, reads, logger, metrics, confirming: false, cancellationToken);

    private static async Task<IResult> CloseAsync(Guid id, HttpContext http, IAuthorizationService authorization,
        PostgresOrderClosure closure, StoreReadQueries reads, ILogger<PostgresOrderClosure> logger, ApiMetrics metrics, bool confirming, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var storeId = await reads.GetVisibleOrderStoreIdAsync(ApplicationAuthorization.GetAccess(http), id, cancellationToken);
        if (storeId is not { } store)
        {
            return TypedResults.NotFound();
        }

        var access = await authorization.AuthorizeAsync(http.User, new RequestedStores(http, [store]), AccessPolicies.OrderWrite);
        if (!access.Succeeded)
        {
            return TypedResults.Forbid();
        }

        var actorId = ApplicationAuthorization.GetActorId(http);
        var correlationId = Guid.Parse(http.TraceIdentifier);
        OrderClosureOutcome outcome;
        if (confirming)
        {
            try
            {
                outcome = await closure.ConfirmWithReplayAsync(actorId, store, id, correlationId, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                metrics.Confirmation("aborted");
                throw;
            }
            catch
            {
                metrics.Confirmation("error");
                throw;
            }
            metrics.Confirmation(outcome);
        }
        else
        {
            outcome = await closure.CancelAsync(actorId, store, id, correlationId, cancellationToken);
        }
        if (outcome == OrderClosureOutcome.Closed)
        {
            logger.LogInformation((int)(confirming ? LogCode.OrderConfirmed : LogCode.OrderCancelled),
                "Order {OrderId} at store {StoreId}", id, store);
        }
        return outcome switch
        {
            OrderClosureOutcome.Closed or OrderClosureOutcome.AlreadyConfirmed => TypedResults.Ok(await reads.GetOrderAsync(store, id, cancellationToken)
                ?? throw new InvalidOperationException("The closed order could not be loaded.")),
            OrderClosureOutcome.NotFound => TypedResults.NotFound(),
            OrderClosureOutcome.StoreUnavailable => TypedResults.Forbid(),
            OrderClosureOutcome.InvalidState => Conflict("order-state-conflict", "Order state conflict",
                confirming ? "Only a reserved order can be confirmed." : "Only a reserved order can be cancelled."),
            OrderClosureOutcome.DeadlineReached => Conflict("order-expiry-reached", "Order expiry reached", "The order's reservation deadline has passed."),
            OrderClosureOutcome.InsufficientStock => Conflict("insufficient-stock", "Insufficient stock", "The reserved stock cannot cover this order."),
            OrderClosureOutcome.ReservationConflict => Conflict("order-reservation-conflict", "Order reservation conflict",
                "The reservations or inventory balances are inconsistent with this order."),
            _ => throw new InvalidOperationException("Unknown order closure result.")
        };
    }

    private static async Task<IResult> CreateAsync(CreateOrderRequest request, HttpContext http, IAuthorizationService authorization,
        PostgresOrderCreation creation, StoreReadQueries reads, LinkGenerator links, ILogger<PostgresOrderCreation> logger, ApiMetrics metrics, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var invalid = request.Validate(http.Request.Headers, out var key);
        if (invalid is not null)
        {
            return invalid;
        }

        var access = await authorization.AuthorizeAsync(http.User, new RequestedStores(http, [request.StoreId]), AccessPolicies.OrderWrite);
        if (!access.Succeeded)
        {
            return TypedResults.Forbid();
        }

        var storeId = ApplicationAuthorization.GetStoreId(http);
        IdempotencyResult result;
        try
        {
            result = await creation.CreateAsync(ApplicationAuthorization.GetActorId(http), storeId, key!,
                request.Items.Select(item => (item.ProductId, item.Quantity)), Guid.Parse(http.TraceIdentifier), cancellationToken);
        }
        catch (OrderStoreUnavailableException)
        {
            metrics.Reservation("store_unavailable");
            return TypedResults.Forbid();
        }
        catch (OrderProductUnavailableException failure)
        {
            metrics.Reservation("product_unavailable");
            var index = Array.FindIndex(request.Items, item => item.ProductId == failure.ProductId);
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                [FormattableString.Invariant($"items[{index}].productId")] = ["Choose an active product from the catalog."]
            });
        }
        catch (OrderStockUnavailableException)
        {
            metrics.Reservation("stock_rejected");
            return Conflict("insufficient-stock", "Insufficient stock", "The store cannot reserve the requested quantities.");
        }
        catch (ArgumentOutOfRangeException failure) when (failure.ParamName is "quantity" or "items")
        {
            metrics.Reservation("invalid_total");
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["items"] = ["The order total exceeds the supported amount. Reduce the requested quantities."]
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            metrics.Reservation("aborted");
            throw;
        }
        catch
        {
            metrics.Reservation("error");
            throw;
        }

        if (result.Outcome == IdempotencyOutcome.Conflict)
        {
            metrics.Reservation("key_conflict");
            return Conflict("idempotency-conflict", "Idempotency conflict", "This key is already bound to a different order request.");
        }

        metrics.Reservation(result.Outcome == IdempotencyOutcome.Replayed ? "replayed" : "reserved");
        var orderId = result.Response?.OrderId ?? throw new InvalidOperationException("The committed order reference is missing.");
        var replayed = result.Outcome == IdempotencyOutcome.Replayed;
        logger.LogInformation((int)(replayed ? LogCode.OrderReplayed : LogCode.OrderCreated),
            "Order {OrderId} at store {StoreId}", orderId, storeId);
        var order = await reads.GetOrderAsync(storeId, orderId, cancellationToken)
            ?? throw new InvalidOperationException("The committed order could not be loaded.");
        var location = links.GetPathByName(http, GetOrderRoute, new { storeId, orderId })
            ?? throw new InvalidOperationException("The order detail route could not be generated.");
        http.Response.Headers[CreateOrderRequest.ReplayHeader] = replayed ? "true" : "false";
        if (replayed)
        {
            http.Response.Headers.Location = location;
            return TypedResults.Ok(order);
        }

        return TypedResults.Created(location, order);
    }

    private static IResult Conflict(string code, string title, string detail) => TypedResults.Problem(
        statusCode: StatusCodes.Status409Conflict, title: title, detail: detail,
        extensions: new Dictionary<string, object?> { ["code"] = code });
}
