using System.Globalization;
using System.Text.Json.Serialization;
using RetailFlow.Application.Idempotency;
using RetailFlow.Application.Orders;

namespace RetailFlow.Api.Orders;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateOrderRequest
{
    public const string Route = "/api/v1/orders";
    public const string IdempotencyHeader = "Idempotency-Key";
    public const string ReplayHeader = "Idempotency-Replayed";

    public required Guid StoreId { get; init; }
    public required OrderLineInput[] Items { get; init; }

    public IResult? Validate(IHeaderDictionary headers, out string? key)
    {
        var values = headers[IdempotencyHeader];
        key = values.Count == 1 ? values[0] : null;
        if (!IdempotencyKey.IsValid(key))
        {
            key = null;
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["idempotencyKey"] = [$"Supply one key of 1 to {IdempotencyKey.MaxLength} ASCII letters, digits, dots, underscores, or hyphens."]
            }, title: "Invalid idempotency key", detail: "Check the Idempotency-Key request header.",
                extensions: new Dictionary<string, object?> { ["code"] = "invalid-idempotency-key" });
        }

        var errors = new Dictionary<string, string[]>();
        if (StoreId == Guid.Empty)
        {
            errors["storeId"] = ["Supply a nonempty store ID."];
        }

        if (Items is not { Length: >= 1 and <= OrderCreationRequestHash.MaxLines })
        {
            errors["items"] = [$"Supply between 1 and {OrderCreationRequestHash.MaxLines} items."];
            return TypedResults.ValidationProblem(errors);
        }

        var products = new HashSet<Guid>();
        for (var index = 0; index < Items.Length; index++)
        {
            var field = string.Create(CultureInfo.InvariantCulture, $"items[{index}]");
            var item = Items[index];
            if (item is null)
            {
                errors[field] = ["Supply an order item."];
                continue;
            }

            if (item.ProductId == Guid.Empty)
            {
                errors[$"{field}.productId"] = ["Supply a nonempty product ID."];
            }
            else if (!products.Add(item.ProductId))
            {
                errors[$"{field}.productId"] = ["Each product can appear only once per order."];
            }

            if (item.Quantity <= 0)
            {
                errors[$"{field}.quantity"] = ["Supply a positive whole number of units."];
            }
        }

        return errors.Count == 0 ? null : TypedResults.ValidationProblem(errors);
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record OrderLineInput
{
    public required Guid ProductId { get; init; }
    public required int Quantity { get; init; }
}
