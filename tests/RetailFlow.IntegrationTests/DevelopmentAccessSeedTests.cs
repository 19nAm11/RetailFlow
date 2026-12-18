using Microsoft.EntityFrameworkCore;
using Npgsql;
using RetailFlow.Infrastructure.Persistence;
using Xunit;

namespace RetailFlow.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
[Trait("Category", "PostgreSql")]
public sealed class DevelopmentAccessSeedTests(PostgreSqlTestDatabase database)
{
    [Fact]
    public Task AccessSeedRequiresExplicitDisposableDatabaseMarker() => database.RunAsync(async (options, ct) =>
    {
        await using var db = new RetailFlowDbContext(options);
        await db.Database.MigrateAsync(ct);
        using var guard = typeof(DevelopmentAccessSeedTests).Assembly.GetManifestResourceStream("RetailFlow.Tests.GuardDevAccess.sql")!;
        using var reader = new StreamReader(guard);
        var sql = await reader.ReadToEndAsync(ct);

        var rejection = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync(sql, ct));
        Assert.Equal(PostgresErrorCodes.CheckViolation, rejection.SqlState);
        Assert.False(await db.UserAccounts.AnyAsync(ct));

        await db.Database.ExecuteSqlRawAsync("""
            DO $test$
            BEGIN
                EXECUTE format('COMMENT ON DATABASE %I IS %L', current_database(), 'RetailFlow disposable development access v1');
            END;
            $test$;
            """, ct);
        await db.Database.ExecuteSqlRawAsync(sql, ct);
        Assert.False(await db.UserAccounts.AnyAsync(ct));
    });
}
