using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using RetailFlow.Api.Persistence;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Persistence;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed class PersistenceTests
{
    [Fact]
    public void DesignTimeAndRuntimeUseTheSameProviderAndModel()
    {
        const string connectionString = "Host=database.invalid;Database=retailflow_test";
        using var services = CreateServices(connectionString);
        using var scope = services.CreateScope();
        var runtime = scope.ServiceProvider.GetRequiredService<RetailFlowDbContext>();
        using var designTime = new RetailFlowDesignTimeDbContextFactory()
            .CreateDbContext([$"--Database:ConnectionString={connectionString}"]);

        Assert.Equal("Npgsql.EntityFrameworkCore.PostgreSQL", runtime.Database.ProviderName);
        Assert.Same(runtime, scope.ServiceProvider.GetRequiredService<RetailFlowDbContext>());
        Assert.True(runtime.Database.CreateExecutionStrategy().RetriesOnFailure);
        Assert.True(designTime.Database.CreateExecutionStrategy().RetriesOnFailure);
        Assert.Equal(typeof(RetailFlowDbContext).Assembly, designTime.GetService<IMigrationsAssembly>().Assembly);

        var schema = designTime.Database.GenerateCreateScript();
        Assert.Equal(schema, runtime.Database.GenerateCreateScript());
        Assert.Contains("CREATE TABLE retailflow.stores", schema);
        Assert.Contains("CREATE TABLE retailflow.products", schema);
        Assert.Contains("CREATE TABLE retailflow.inventory", schema);
        Assert.Contains("CREATE TABLE retailflow.inventory_movements", schema);
        Assert.Contains("CREATE TABLE retailflow.orders", schema);
        Assert.Contains("CREATE TABLE retailflow.order_items", schema);
        Assert.Contains("CREATE TABLE retailflow.stock_reservations", schema);
        Assert.Contains("CREATE TABLE retailflow.outbox_events", schema);
        Assert.Contains("CREATE TABLE retailflow.processed_messages", schema);
        Assert.Contains("CREATE TABLE retailflow.idempotency_records", schema);
        Assert.Contains("CREATE TABLE retailflow.users", schema);
        Assert.Contains("CREATE TABLE retailflow.store_memberships", schema);
        Assert.Contains("CREATE TABLE retailflow.access_audit", schema);
    }

    internal static ServiceProvider CreateServices(string connectionString)
    {
        var services = new ServiceCollection();
        services.Configure<DatabaseOptions>(options => options.ConnectionString = connectionString);
        return services.AddRetailFlowPersistence().BuildServiceProvider();
    }
}
