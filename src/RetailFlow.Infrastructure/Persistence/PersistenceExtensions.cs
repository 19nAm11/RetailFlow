using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RetailFlow.Application.Catalog;
using RetailFlow.Application.Events;
using RetailFlow.Application.Inventory;
using RetailFlow.Application.Stores;
using RetailFlow.Infrastructure.Configuration;

namespace RetailFlow.Infrastructure.Persistence;

public static class PersistenceExtensions
{
    public static IServiceCollection AddRetailFlowPersistence(this IServiceCollection services)
    {
        services.AddDbContext<RetailFlowDbContext>((provider, options) =>
            options.UseRetailFlowPostgres(provider.GetRequiredService<IOptions<DatabaseOptions>>().Value.ConnectionString));
        services.AddSingleton(IntegrationEventJsonContext.Default);
        services.AddScoped<PostgresOutboxDispatch>();
        services.AddScoped<PostgresProcessedMessages>();
        services.AddScoped<IdempotencyExecutor>();
        services.AddScoped<PostgresOrderCreation>();
        services.AddScoped<PostgresOrderClosure>();
        services.AddScoped<ApplicationAccessResolver>();
        services.AddScoped<ApplicationUserDirectory>();
        services.AddScoped<StoreReadQueries>();
        services.AddScoped<SalesAnalyticsQueries>();
        services.AddScoped<IStoreWriter, PostgresStoreWriter>();
        services.AddScoped<IProductCatalog, PostgresProductCatalog>();
        services.AddScoped<IInventoryPersistence, PostgresInventoryPersistence>();
        services.AddScoped<InventoryService>();
        return services;
    }

    public static DbContextOptionsBuilder UseRetailFlowPostgres(this DbContextOptionsBuilder options, string connectionString) =>
        options.EnableSensitiveDataLogging(false).EnableDetailedErrors(false).UseNpgsql(connectionString, postgres =>
        {
            postgres.MigrationsAssembly(typeof(RetailFlowDbContext).Assembly.GetName().Name);
            postgres.MigrationsHistoryTable("__ef_migrations_history", RetailFlowDbContext.Schema);
            postgres.EnableRetryOnFailure(maxRetryCount: 3, maxRetryDelay: TimeSpan.FromSeconds(2), errorCodesToAdd: null);
        });
}
