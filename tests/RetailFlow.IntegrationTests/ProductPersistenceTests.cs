using Microsoft.EntityFrameworkCore;
using Npgsql;
using RetailFlow.Domain.Catalog;
using RetailFlow.Infrastructure.Persistence;
using Xunit;

namespace RetailFlow.IntegrationTests;

[Collection(PostgreSqlTestCollection.Name)]
[Trait("Category", "PostgreSql")]
public sealed class ProductPersistenceTests(PostgreSqlTestDatabase database)
{
    private static readonly DateTime CreatedAt = new(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);

    public static TheoryData<decimal, string, string> InvalidPricing => new()
    {
        { -0.01m, "USD", "ck_products_unit_price_valid" },
        { 0.001m, "USD", "ck_products_unit_price_valid" },
        { 1.005m, "USD", "ck_products_unit_price_valid" },
        { 9_999_999_999.991m, "USD", "ck_products_unit_price_valid" },
        { Product.MaxUnitPrice + 0.01m, "USD", "ck_products_unit_price_valid" },
        { 1m, "EUR", "ck_products_currency_usd" },
        { 1m, "usd", "ck_products_currency_usd" }
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task DuplicateNormalizedSkusAreRejectedForActiveAndInactiveProducts(bool firstIsActive) =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            var first = new Product(Guid.NewGuid(), " rf-001 ", "Bottle", " Insulated ", 21.15m, CreatedAt);
            first.SetActive(firstIsActive, CreatedAt.AddHours(1));

            await using (var setup = new RetailFlowDbContext(options))
            {
                await setup.Database.MigrateAsync(cancellationToken);
                setup.Products.Add(first);
                setup.Products.Add(new Product(Guid.NewGuid(), "RF-002", "Sample", null, 0, CreatedAt));
                await setup.SaveChangesAsync(cancellationToken);
            }

            await using var db = new RetailFlowDbContext(options);
            var saved = await db.Products.AsNoTracking().SingleAsync(product => product.Id == first.Id, cancellationToken);
            Assert.Equal("RF-001", saved.Sku);
            Assert.Equal("Bottle", saved.Name);
            Assert.Equal("Insulated", saved.Description);
            Assert.Equal(21.15m, saved.UnitPrice);
            Assert.Equal("USD", saved.Currency);
            Assert.Equal(firstIsActive, saved.IsActive);
            Assert.Equal(CreatedAt, saved.CreatedAtUtc);
            Assert.Equal(first.UpdatedAtUtc, saved.UpdatedAtUtc);
            Assert.Equal(DateTimeKind.Utc, saved.UpdatedAtUtc.Kind);

            db.Products.Add(new Product(Guid.NewGuid(), " Rf-001 ", "Duplicate", null, 10, CreatedAt));
            var failure = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(cancellationToken));
            var postgres = Assert.IsType<PostgresException>(failure.InnerException);
            Assert.Equal(PostgresErrorCodes.UniqueViolation, postgres.SqlState);
            Assert.Equal("uq_products_sku", postgres.ConstraintName);
        });

    [Theory]
    [MemberData(nameof(InvalidPricing))]
    public Task PostgreSqlRejectsInvalidPricingEvenWhenDomainIsBypassed(decimal unitPrice, string currency, string constraint) =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync(cancellationToken);

            var failure = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO retailflow.products (id, sku, name, unit_price, currency, is_active, created_at, updated_at)
                VALUES ({Guid.NewGuid()}, 'RF-001', 'Bottle', {unitPrice}, {currency}, TRUE, {CreatedAt}, {CreatedAt});
                """, cancellationToken));

            Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
            Assert.Equal(constraint, failure.ConstraintName);
        });

    [Fact]
    public Task UpgradingKeepsExistingProductsInactiveUntilTheirPricesAreReviewed() =>
        database.RunAsync(async (options, cancellationToken) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await db.Database.MigrateAsync("20261208183640_InitialReferenceAndAccess", cancellationToken);
            var id = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO retailflow.products (id, sku, name, created_at)
                VALUES ({id}, 'LEGACY-001', 'Existing Product', {CreatedAt});
                """, cancellationToken);

            await db.Database.MigrateAsync(cancellationToken);

            var product = await db.Products.SingleAsync(cancellationToken);
            Assert.Equal(id, product.Id);
            Assert.Equal("LEGACY-001", product.Sku);
            Assert.Equal("Existing Product", product.Name);
            Assert.Null(product.Description);
            Assert.False(product.IsActive);
            Assert.Equal(0m, product.UnitPrice);
            Assert.Equal("USD", product.Currency);
            Assert.Equal(CreatedAt, product.CreatedAtUtc);
            Assert.Equal(CreatedAt, product.UpdatedAtUtc);
        });
}
