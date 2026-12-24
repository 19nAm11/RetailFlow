using RetailFlow.Infrastructure.Observability;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.OpenApi;
using RetailFlow.Api.Authentication;
using RetailFlow.Api.Http;
using RetailFlow.Application.Catalog;
using RetailFlow.Domain.Catalog;

namespace RetailFlow.Api.Products;

internal static class ProductEndpoints
{
    private const string GetProductRoute = "GetProduct";

    public static void MapRetailFlowProducts(this WebApplication app)
    {
        var products = app.MapGroup("/api/v1/products").WithTags("Products").RequireAuthorization(AccessPolicies.AdminOnly);
        products.MapGet("", ListProductsAsync).WithName("ListProducts").WithSummary("List catalog products")
            .WithDescription($"""
                Requires a RetailFlow Admin grant and MFA. Use `search` for a case-insensitive literal substring of a name or SKU
                (1–{Product.MaxNameLength} characters after trimming). `isActive=true` or `isActive=false` filters by status.
                `sort` accepts `sku`, `-sku`, `name`, or `-name`, and defaults to `sku`. `limit` accepts 1–{QueryValues.MaxLimit},
                with a default of {QueryValues.DefaultLimit}. Repeat the same options with the returned `nextCursor` to read the next page.
                """)
            .Produces<ProductPage>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        products.MapPost("", CreateProductAsync).WithName("CreateProduct").WithSummary("Create a catalog product")
            .WithDescription(FormattableString.Invariant($"""
                Requires a bearer access token, a RetailFlow Admin grant, and MFA. SKU and name are required, trimmed,
                and limited to {Product.MaxSkuLength} and {Product.MaxNameLength} characters respectively. Both exclude control characters,
                and SKU is stored in uppercase. An optional description is trimmed and limited to {Product.MaxDescriptionLength} characters.
                Submit `unitPrice` as a JSON number between 0.00 and {Product.MaxUnitPrice:F2} in whole USD cents.
                `isActive` is a JSON boolean and defaults to true. A SKU already in use returns `409 product-sku-conflict`.
                """))
            .Produces<ProductResponse>(StatusCodes.Status201Created).ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status415UnsupportedMediaType)
            .AddOpenApiOperationTransformer((operation, _, _) =>
            {
                if (operation.Responses?["201"] is OpenApiResponse created)
                {
                    created.Headers ??= new Dictionary<string, IOpenApiHeader>();
                    created.Headers["Location"] = new OpenApiHeader
                    {
                        Description = "URI of the created product.",
                        Required = true,
                        Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "uri-reference" }
                    };
                }

                return Task.CompletedTask;
            });

        products.MapGet("/{productId:guid}", GetProductAsync).WithName(GetProductRoute).WithSummary("Get a catalog product")
            .WithDescription("Returns master data for an active or inactive product. Use store inventory routes for stock balances. " +
                "Requires a bearer access token, a RetailFlow Admin grant, and MFA.")
            .Produces<ProductResponse>().ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status404NotFound);

        products.MapPatch("/{productId:guid}", UpdateProductAsync).WithName("UpdateProduct").WithSummary("Update a catalog product")
            .WithDescription("Requires an Admin grant and MFA. Supply at least one of name, description, unitPrice, or isActive. " +
                "Use a null description to clear it. Deactivation blocks new reservations. Existing reservations follow the order lifecycle.")
            .Produces<ProductResponse>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status415UnsupportedMediaType);
    }

    private static async Task<IResult> ListProductsAsync([AsParameters] ProductListRequest request, HttpContext http,
        IProductCatalog catalog, ProductListCursor cursor, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var query = http.Request.Query;
        var errors = new Dictionary<string, string[]>();
        var options = request.ReadOptions(query, errors);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var scope = new ProductListScope(ApplicationAuthorization.GetActorId(http), options);
        ProductListPosition? after = null;
        if (query.ContainsKey("cursor"))
        {
            after = cursor.Decode(request.Cursor ?? string.Empty, scope);
            if (after is null)
            {
                return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid cursor",
                    detail: "Use a valid cursor from a previous page with the same query options.",
                    extensions: new Dictionary<string, object?> { ["code"] = "invalid-cursor" });
            }
        }

        var items = await catalog.ListAsync(options, after, cancellationToken);
        string? nextCursor = null;
        if (items.Count > options.Limit)
        {
            items.RemoveAt(options.Limit);
            nextCursor = cursor.Encode(scope, ProductListRequest.Position(options, items[^1]));
        }

        return TypedResults.Ok(new ProductPage(items, nextCursor));
    }

    private static async Task<IResult> CreateProductAsync(CreateProductRequest request, HttpContext http, CreateProduct createProduct,
        ILogger<CreateProduct> logger, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var result = await createProduct.ExecuteAsync(new CreateProductCommand(request.Sku, request.Name, request.UnitPrice,
            request.Description, request.IsActive), cancellationToken);

        switch (result)
        {
            case CreateProductResult.Created(var product):
                logger.LogInformation((int)LogCode.ProductCreated, "Product {ProductId} created", product.Id);
                return TypedResults.CreatedAtRoute(ProductResponse.From(product), GetProductRoute, new { productId = product.Id });
            case CreateProductResult.Invalid(var field, var message):
                return TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });
            case CreateProductResult.DuplicateSku:
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Product SKU already in use",
                    detail: "A product with this SKU already exists.", extensions: new Dictionary<string, object?> { ["code"] = "product-sku-conflict" });
            default:
                throw new InvalidOperationException("Unexpected product creation result.");
        }
    }

    private static async Task<Results<Ok<ProductResponse>, NotFound>> GetProductAsync(Guid productId, HttpContext http, IProductCatalog catalog,
        CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var product = await catalog.GetDetailsAsync(productId, cancellationToken);
        return product is null ? TypedResults.NotFound() : TypedResults.Ok(product);
    }

    private static async Task<IResult> UpdateProductAsync(Guid productId, UpdateProductRequest request, HttpContext http,
        UpdateProduct updateProduct, StoreProductCache cache, ILogger<UpdateProduct> logger, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (request.Name is null && !request.HasDescription && !request.HasUnitPrice && !request.HasIsActive)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["body"] = ["Supply at least one editable field."] });
        }

        var command = new UpdateProductCommand(productId, request.Name, request.Description, request.HasDescription,
            request.HasUnitPrice ? request.UnitPrice : null, request.HasIsActive ? request.IsActive : null);
        var result = await updateProduct.ExecuteAsync(command, cancellationToken);
        switch (result)
        {
            case UpdateProductResult.Success(var product, var changed):
                if (changed)
                {
                    await cache.InvalidateAsync(product.Id);
                    logger.LogInformation((int)LogCode.ProductUpdated, "Product {ProductId} updated. Active {IsActive}", product.Id, product.IsActive);
                }

                return TypedResults.Ok(product);
            case UpdateProductResult.Invalid(var field, var message):
                return TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });
            case UpdateProductResult.Missing:
                return TypedResults.NotFound();
            case UpdateProductResult.Conflict:
                return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Product update conflict",
                    detail: "The product changed during the update. Read its current state before retrying.",
                    extensions: new Dictionary<string, object?> { ["code"] = "product-update-conflict" });
            default:
                throw new InvalidOperationException("Unexpected product update result.");
        }
    }

    private sealed record CreateProductRequest(string Sku, string Name,
        [property: JsonConverter(typeof(ExactPriceConverter))] decimal UnitPrice, string? Description = null, bool IsActive = true);

    private sealed class ExactPriceConverter : JsonConverter<decimal>
    {
        public override decimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            // Decimal parsing can silently round a sub-cent value or underflow to zero.
            // Compare JSON numbers by value so exact exponent forms and trailing zeros remain valid.
            var number = JsonElement.ParseValue(ref reader);
            if (number.ValueKind != JsonValueKind.Number || !number.TryGetDecimal(out var value) ||
                !JsonElement.DeepEquals(number, JsonSerializer.SerializeToElement(value)))
            {
                throw new JsonException();
            }
            return value;
        }

        public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options) =>
            writer.WriteNumberValue(value);
    }

    private sealed class UpdateProductRequest
    {
        [DisallowNull]
        public string? Name { get; init; }

        public string? Description
        {
            get;
            init
            {
                field = value;
                HasDescription = true;
            }
        }

        [JsonConverter(typeof(ExactPriceConverter))]
        public decimal UnitPrice
        {
            get;
            init
            {
                field = value;
                HasUnitPrice = true;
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

        internal bool HasDescription { get; private set; }
        internal bool HasUnitPrice { get; private set; }
        internal bool HasIsActive { get; private set; }
    }

    private sealed record ProductPage(IReadOnlyList<ProductListItem> Items, string? NextCursor);
}
