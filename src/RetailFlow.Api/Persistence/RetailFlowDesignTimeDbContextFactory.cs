using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Persistence;

namespace RetailFlow.Api.Persistence;

public sealed class RetailFlowDesignTimeDbContextFactory : IDesignTimeDbContextFactory<RetailFlowDbContext>
{
    public RetailFlowDbContext CreateDbContext(string[] args)
    {
        var assembly = typeof(RetailFlowDesignTimeDbContextFactory).Assembly;
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ApplicationName = assembly.GetName().Name,
            ContentRootPath = Path.GetDirectoryName(assembly.Location)
        });
        var connectionString = builder.Configuration[$"{DatabaseOptions.SectionName}:{nameof(DatabaseOptions.ConnectionString)}"];
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("Set Database__ConnectionString or configure the API's Development User Secrets before running EF Core tools.");
        }

        var options = new DbContextOptionsBuilder<RetailFlowDbContext>();
        options.UseRetailFlowPostgres(connectionString);
        return new RetailFlowDbContext(options.Options);
    }
}
