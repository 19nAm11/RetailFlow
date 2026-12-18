namespace RetailFlow.Api.Inventory;

internal static class InventoryProblems
{
    public static IResult InvalidCursor() => Create(StatusCodes.Status400BadRequest, "invalid-cursor", "Invalid cursor",
        "Use a valid cursor from a previous page with the same store and query options.");

    public static IResult InsufficientStock() => Create(StatusCodes.Status409Conflict, "insufficient-stock", "Insufficient stock",
        "This correction exceeds the available stock. Refresh the balance and reduce the quantity.");

    public static IResult QuantityOverflow() => Create(StatusCodes.Status409Conflict, "inventory-balance-conflict", "Inventory balance conflict",
        "This adjustment would exceed the maximum on-hand quantity.");

    public static IResult UpdateConflict() => Create(StatusCodes.Status409Conflict, "inventory-update-conflict", "Inventory update conflict",
        "The inventory balance could not be updated because its state changed. Refresh the balance before retrying.");

    private static IResult Create(int status, string code, string title, string detail) => TypedResults.Problem(
        statusCode: status, title: title, detail: detail, extensions: new Dictionary<string, object?> { ["code"] = code });
}
