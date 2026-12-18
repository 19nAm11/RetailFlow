using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using RetailFlow.Application.Idempotency;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Orders;
using HttpJsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace RetailFlow.Api.Orders;

internal static class OrderCreationOpenApi
{
    public static async Task DescribeAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context,
        CancellationToken cancellationToken)
    {
        if (!document.Paths.TryGetValue(CreateOrderRequest.Route, out var path) ||
            path.Operations is null || !path.Operations.TryGetValue(HttpMethod.Post, out var operation) || operation is null)
        {
            return;
        }

        var responseSchema = await context.GetOrCreateSchemaAsync(typeof(OrderDetails), cancellationToken: cancellationToken);
        var validationSchema = await context.GetOrCreateSchemaAsync(typeof(HttpValidationProblemDetails),
            cancellationToken: cancellationToken);
        var problemSchema = await context.GetOrCreateSchemaAsync(typeof(ProblemDetails), cancellationToken: cancellationToken);
        var serializer = context.ApplicationServices.GetRequiredService<IOptions<HttpJsonOptions>>().Value.SerializerOptions;
        var createdAt = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
        var order = new OrderDetails(Guid.Parse("55e347aa-d2e3-44e4-8552-d6d536ec13c0"),
            Guid.Parse("f7d83b4d-c7f9-4b29-846a-1e0a0d0316c3"), OrderStatus.Reserved, 16.50m, "USD",
            createdAt, createdAt.AddMinutes(15), null,
            [
                new(Guid.Parse("e04dcdf4-574a-4ccc-9a57-93da3dbcbed5"), "BOTTLE-01", 2, 4.50m, 9.00m),
                new(Guid.Parse("821e31b3-d5ff-47d3-b5ac-ffada59ad15a"), "MUG-01", 1, 7.50m, 7.50m)
            ]);
        var replay = order with { Status = OrderStatus.Confirmed, ClosedAt = createdAt.AddMinutes(5) };
        var request = new CreateOrderRequest
        {
            StoreId = order.StoreId,
            Items = order.Items.Select(line => new OrderLineInput { ProductId = line.ProductId, Quantity = line.Quantity }).ToArray()
        };
        var location = $"/api/v1/stores/{order.StoreId:D}/orders/{order.Id:D}";

        document.AddComponent("bearer", new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "JWT"
        });
        operation.Security = [new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("bearer", document)] = [] }];
        operation.Parameters =
        [
            new OpenApiParameter
            {
                Name = CreateOrderRequest.IdempotencyHeader,
                In = ParameterLocation.Header,
                Required = true,
                Description = "One case-sensitive key scoped to the authenticated user and order creation operation. The store is part of the request payload.",
                Schema = new OpenApiSchema
                {
                    Type = JsonSchemaType.String,
                    MinLength = 1,
                    MaxLength = IdempotencyKey.MaxLength,
                    Pattern = FormattableString.Invariant($"^[A-Za-z0-9._-]{{1,{IdempotencyKey.MaxLength}}}$")
                },
                Example = JsonValue.Create("cart-20260101-001")
            }
        ];
        operation.RequestBody = new OpenApiRequestBody
        {
            Required = true,
            Content = JsonContent(RequestSchema(), JsonSerializer.SerializeToNode(request, serializer))
        };
        operation.Responses = new OpenApiResponses
        {
            ["201"] = Success("Order reserved and committed.", responseSchema, JsonSerializer.SerializeToNode(order, serializer), location, false),
            ["200"] = Success("Equivalent replay of a previously created order.", responseSchema,
                JsonSerializer.SerializeToNode(replay, serializer), location, true),
            ["400"] = Problem("Invalid body, unknown or inactive products, or a missing or invalid idempotency key.", validationSchema),
            ["401"] = Problem("Authentication required.", problemSchema),
            ["403"] = Problem("The caller lacks OrderWrite for the requested store, or the store is unavailable to the caller.", problemSchema),
            ["409"] = Problem("Stock is unavailable or this key is already bound to a different cart.", problemSchema),
            ["413"] = Problem("Request body exceeds the size limit.", problemSchema),
            ["415"] = Problem("Unsupported content type.", problemSchema)
        };
    }

    private static OpenApiSchema RequestSchema() => new()
    {
        Type = JsonSchemaType.Object,
        AdditionalPropertiesAllowed = false,
        Required = new HashSet<string> { "storeId", "items" },
        Properties = new Dictionary<string, IOpenApiSchema>
        {
            ["storeId"] = IdSchema("ID of the single store supplying all lines. The all-zero UUID is invalid."),
            ["items"] = new OpenApiSchema
            {
                Type = JsonSchemaType.Array,
                MinItems = 1,
                MaxItems = OrderCreationRequestHash.MaxLines,
                Description = "Each product ID can appear only once across all items.",
                Items = new OpenApiSchema
                {
                    Type = JsonSchemaType.Object,
                    AdditionalPropertiesAllowed = false,
                    Required = new HashSet<string> { "productId", "quantity" },
                    Properties = new Dictionary<string, IOpenApiSchema>
                    {
                        ["productId"] = IdSchema("A nonempty product UUID."),
                        ["quantity"] = new OpenApiSchema
                        {
                            Type = JsonSchemaType.Integer,
                            Format = "int32",
                            Minimum = "1",
                            Maximum = int.MaxValue.ToString(CultureInfo.InvariantCulture)
                        }
                    }
                }
            }
        }
    };

    private static OpenApiSchema IdSchema(string description) =>
        new() { Type = JsonSchemaType.String, Format = "uuid", Description = description };

    private static OpenApiResponse Success(string description, IOpenApiSchema schema, JsonNode? example, string location, bool replayed) =>
        new()
        {
            Description = description,
            Content = JsonContent(schema, example),
            Headers = new Dictionary<string, IOpenApiHeader>
            {
                ["Location"] = new OpenApiHeader
                {
                    Required = true,
                    Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "uri-reference" },
                    Example = JsonValue.Create(location)
                },
                [CreateOrderRequest.ReplayHeader] = new OpenApiHeader
                {
                    Required = true,
                    Schema = new OpenApiSchema { Type = JsonSchemaType.Boolean },
                    Example = JsonValue.Create(replayed)
                }
            }
        };

    private static Dictionary<string, OpenApiMediaType> JsonContent(IOpenApiSchema schema, JsonNode? example) =>
        new() { ["application/json"] = new OpenApiMediaType { Schema = schema, Example = example } };

    private static OpenApiResponse Problem(string description, IOpenApiSchema schema) => new()
    {
        Description = description,
        Content = new Dictionary<string, OpenApiMediaType> { ["application/problem+json"] = new OpenApiMediaType { Schema = schema } }
    };
}
