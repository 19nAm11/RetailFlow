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
using RetailFlow.Infrastructure.Observability;
using RetailFlow.Infrastructure.Persistence;

string? hostEnvironment = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
    ?? Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
try
{
    var builder = WebApplication.CreateBuilder(args);
    hostEnvironment = builder.Environment.EnvironmentName;
    var deployment = DeploymentConfiguration.Read(builder.Configuration, builder.Environment);
    using var metrics = TelemetryExport.StartMetrics(builder.Configuration, LogService.Api, hostEnvironment, ApiMetrics.MeterName);
    using var tracing = OperationalTracing.Start(builder.Configuration, LogService.Api, hostEnvironment);
    builder.Services.AddRetailFlowApiOptions(builder.Configuration, deployment);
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
    builder.AddRetailFlowHttp(deployment.IsHosted);
    builder.AddRetailFlowAuthentication();
    builder.Services.AddRetailFlowHealth(builder.Configuration, deployment.IsHosted);
    if (builder.Environment.IsDevelopment())
    {
        builder.Services.AddOpenApi("v1", options =>
        {
            options.AddDocumentTransformer(OrderCreationOpenApi.DescribeAsync);
            options.AddDocumentTransformer(ApiRateLimiting.DescribeAsync);
        });
    }

    var app = builder.Build();
    app.UseRetailFlowHttp(deployment.IsHosted);
    app.UseAuthentication();
    app.UseRateLimiter();
    app.UseAuthorization();
    app.Use(ApiHttpDefaults.ValidateQueryAsync);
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
    return 0;
}
// Hosted test runners and EF tooling own the entry point and must observe startup exceptions.
catch (Exception error) when (System.Reflection.Assembly.GetEntryAssembly() == typeof(Program).Assembly)
{
    return OperationalLogging.HostFailed(error, LogService.Api, hostEnvironment);
}

public partial class Program
{
}
