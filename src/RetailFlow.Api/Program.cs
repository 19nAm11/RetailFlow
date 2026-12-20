using System.Threading.RateLimiting;
using Microsoft.AspNetCore.DataProtection;
using RetailFlow.Api.Analytics;
using RetailFlow.Api.Authentication;
using RetailFlow.Api.Health;
using RetailFlow.Api.Http;
using RetailFlow.Api.Inventory;
using RetailFlow.Api.Orders;
using RetailFlow.Api.Products;
using RetailFlow.Api.Stores;
using RetailFlow.Api.Users;
using RetailFlow.Application.Catalog;
using RetailFlow.Application.Stores;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Persistence;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddRetailFlowApiOptions(builder.Configuration);
builder.Services.AddRetailFlowPersistence();
builder.Services.AddScoped<CreateProduct>();
builder.Services.AddScoped<UpdateProduct>();
builder.Services.AddOptions<RedisOptions>()
    .Validate(options => !options.Enabled || options.CatalogNamespace is { Length: >= 1 and <= 64 } name &&
        name.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'),
        "Redis:CatalogNamespace is required when API caching is enabled. Use 1 to 64 ASCII letters, digits, hyphens, or underscores.")
    .ValidateOnStart();
builder.Services.AddSingleton<StoreProductCache>();
builder.Services.AddScoped<CreateStore>();
builder.Services.AddScoped<UpdateStore>();
builder.Services.AddDataProtection().SetApplicationName("RetailFlow.Api");
builder.Services.AddSingleton<StoreListCursor>();
builder.Services.AddSingleton<OrderListCursor>();
builder.Services.AddSingleton<ProductListCursor>();
builder.Services.AddSingleton<StoreCatalogCursor>();
builder.Services.AddSingleton<InventoryListCursor>();
builder.Services.AddSingleton<MovementHistoryCursor>();
builder.Services.AddSingleton<AdminUserListCursor>();
builder.AddRetailFlowHttp();
builder.AddRetailFlowAuthentication();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("InvitationAcceptance", http =>
        RateLimitPartition.GetFixedWindowLimiter(http.User.FindFirst("sub")!.Value, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 20,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        }));
});
builder.Services.AddRetailFlowHealth();
if (builder.Environment.IsDevelopment())
{
    builder.Services.AddOpenApi("v1", options => options.AddDocumentTransformer(OrderCreationOpenApi.DescribeAsync));
}

var app = builder.Build();
app.UseRetailFlowHttp();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.MapRetailFlowHealth();
app.MapRetailFlowUsers();
app.MapRetailFlowStores();
app.MapRetailFlowProducts();
app.MapRetailFlowStoreCatalog();
app.MapRetailFlowInventory();
app.MapRetailFlowOrders();
SalesAnalyticsEndpoints.Map(app);

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi().AddEndpointFilter((context, next) =>
        HealthProbeAccess.IsLocal(context.HttpContext.Connection.RemoteIpAddress)
            ? next(context)
            : ValueTask.FromResult<object?>(TypedResults.StatusCode(StatusCodes.Status403Forbidden)));
}

await app.RunAsync();

public partial class Program
{
}
