using Microsoft.EntityFrameworkCore;
using Npgsql;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Persistence;
using Xunit;

namespace RetailFlow.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
[Trait("Category", "PostgreSql")]
public sealed class StorePersistenceTests(PostgreSqlTestDatabase database)
{
    [Theory]
    [InlineData(" fl_tampa-01 ", "FL_TAMPA-01", true)]
    [InlineData("FL_TAMPA-01", " fl_Tampa-01 ", false)]
    public Task PostgreSqlRejectsDuplicateNormalizedCodesForActiveAndInactiveStores(
        string firstCode, string duplicateCode, bool firstIsActive) =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            var createdAt = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
            var store = new Store(Guid.NewGuid(), firstCode, "North", "Tampa", "FL", "US", createdAt);
            store.SetActive(firstIsActive, createdAt.AddMinutes(1));

            await using (var setup = new RetailFlowDbContext(options))
            {
                await setup.Database.MigrateAsync(cancellationToken);
                setup.Stores.Add(store);
                setup.Stores.Add(new Store(Guid.NewGuid(), "FL_TAMPA-02", "South", "Tampa", null, "US", createdAt));
                await setup.SaveChangesAsync(cancellationToken);
            }

            await using var db = new RetailFlowDbContext(options);
            var reloaded = await db.Stores.AsNoTracking().SingleAsync(row => row.Id == store.Id, cancellationToken);
            Assert.Equal("FL_TAMPA-01", reloaded.Code);
            Assert.Equal("Tampa", reloaded.City);
            Assert.Equal("FL", reloaded.Region);
            Assert.Equal("US", reloaded.CountryCode);
            Assert.Equal(firstIsActive, reloaded.IsActive);
            Assert.Equal(createdAt, reloaded.CreatedAtUtc);
            Assert.Equal(store.UpdatedAtUtc, reloaded.UpdatedAtUtc);
            Assert.Equal(DateTimeKind.Utc, reloaded.UpdatedAtUtc.Kind);

            db.Stores.Add(new Store(Guid.NewGuid(), duplicateCode, "Duplicate", "Orlando", null, "US", createdAt));
            var failure = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(cancellationToken));
            var postgres = Assert.IsType<PostgresException>(failure.InnerException);
            Assert.Equal(PostgresErrorCodes.UniqueViolation, postgres.SqlState);
            Assert.Equal("uq_stores_code", postgres.ConstraintName);
        });
}
