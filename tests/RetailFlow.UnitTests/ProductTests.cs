using RetailFlow.Domain.Catalog;
using Xunit;
using static RetailFlow.Tests.Shared.RetailFixture;

namespace RetailFlow.UnitTests;

public sealed class ProductTests
{
    [Fact]
    public void PartialUpdateValidatesTheWholeChangeAndDistinguishesOmittedDescriptionFromClearingIt()
    {
        var product = new Product(ProductId(1), "BOTTLE", "Bottle", "Reusable", 19.99m, CreatedAt);
        var next = CreatedAt.AddMinutes(1);
        Assert.Throws<ArgumentOutOfRangeException>(() => product.Update("New", null, true, 2.005m, false, next));
        Assert.Equal(("Bottle", "Reusable", 19.99m, true, CreatedAt),
            (product.Name, product.Description, product.UnitPrice, product.IsActive, product.UpdatedAtUtc));

        Assert.True(product.Update(null, null, false, 12.50m, false, next));
        Assert.Equal(("Reusable", 12.50m, false), (product.Description, product.UnitPrice, product.IsActive));
        Assert.False(product.Update(" Bottle ", null, false, null, null, next.AddMinutes(1)));
        Assert.Equal(next, product.UpdatedAtUtc);
        Assert.True(product.Update(null, null, true, null, null, next.AddMinutes(2)));
        Assert.Null(product.Description);
        Assert.Equal((12.50m, false), (product.UnitPrice, product.IsActive));
    }

    public static TheoryData<decimal> InvalidPrices => new() { -0.01m, 0.001m, 12.345m, Product.MaxUnitPrice + 0.01m };

    [Theory]
    [MemberData(nameof(InvalidPrices))]
    public void InvalidPricesAreRejectedOnCreationAndUpdate(decimal unitPrice)
    {
        var product = CreateProduct();

        Assert.Equal("unitPrice", Assert.Throws<ArgumentOutOfRangeException>(() => CreateProduct(unitPrice)).ParamName);
        Assert.Equal("unitPrice", Assert.Throws<ArgumentOutOfRangeException>(() =>
            product.SetUnitPrice(unitPrice, CreatedAt.AddMinutes(1))).ParamName);
        Assert.Equal(19.99m, product.UnitPrice);
        Assert.Equal(CreatedAt, product.UpdatedAtUtc);
    }

    [Fact]
    public void NewProductNormalizesItsDetailsAndUsesFixedUsd()
    {
        var id = ProductId(1);
        var product = new Product(id, "  rf-001  ", " Water Bottle ", " Stainless steel ", 0m, CreatedAt);

        Assert.Equal(id, product.Id);
        Assert.Equal("RF-001", product.Sku);
        Assert.Equal("Water Bottle", product.Name);
        Assert.Equal("Stainless steel", product.Description);
        Assert.Equal(0m, product.UnitPrice);
        Assert.Equal("USD", product.Currency);
        Assert.True(product.IsActive);
        Assert.Equal(CreatedAt, product.CreatedAtUtc);
        Assert.Equal(CreatedAt, product.UpdatedAtUtc);
        Assert.Equal(DateTimeKind.Utc, product.UpdatedAtUtc.Kind);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("RF\n001")]
    public void InvalidSkusAreRejected(string sku)
    {
        Assert.Equal("sku", Assert.ThrowsAny<ArgumentException>(() => CreateProduct(sku: sku)).ParamName);
    }

    [Fact]
    public void RequiredFieldsAndLengthLimitsAreValidated()
    {
        Assert.Equal("id", Assert.Throws<ArgumentException>(() =>
            new Product(Guid.Empty, "RF-001", "Bottle", null, 0m, CreatedAt)).ParamName);
        Assert.Equal("sku", Assert.Throws<ArgumentException>(() =>
            CreateProduct(sku: new string('X', Product.MaxSkuLength + 1))).ParamName);
        Assert.Equal("name", Assert.Throws<ArgumentException>(() =>
            new Product(ProductId(1), "RF-001", " ", null, 0m, CreatedAt)).ParamName);
        Assert.Equal("name", Assert.Throws<ArgumentException>(() =>
            new Product(ProductId(1), "RF-001", new string('X', Product.MaxNameLength + 1), null, 0m, CreatedAt)).ParamName);
        Assert.Equal("description", Assert.Throws<ArgumentException>(() =>
            new Product(ProductId(1), "RF-001", "Bottle", new string('X', Product.MaxDescriptionLength + 1), 0m, CreatedAt)).ParamName);
    }

    [Fact]
    public void UpdatesPreserveIdentityAndAdvanceAuditTimeOnlyOnChanges()
    {
        var product = CreateProduct();
        var id = product.Id;
        var changedAt = CreatedAt.AddMinutes(1);

        product.SetUnitPrice(Product.MaxUnitPrice, changedAt);
        product.UpdateDetails(" Travel Bottle ", "   ", changedAt.AddMinutes(1));
        product.SetActive(false, changedAt.AddMinutes(2));
        product.SetActive(false, changedAt.AddMinutes(3));

        Assert.Equal(Product.MaxUnitPrice, product.UnitPrice);
        Assert.Equal("Travel Bottle", product.Name);
        Assert.Null(product.Description);
        Assert.False(product.IsActive);
        Assert.Equal(changedAt.AddMinutes(2), product.UpdatedAtUtc);
        Assert.Equal(CreatedAt, product.CreatedAtUtc);
        Assert.Equal(id, product.Id);
        Assert.Equal("RF-001", product.Sku);
    }

    [Fact]
    public void NonUtcAndBackdatedTimestampsAreRejected()
    {
        var unspecified = DateTime.SpecifyKind(CreatedAt, DateTimeKind.Unspecified);
        var product = CreateProduct();
        product.SetActive(false, CreatedAt.AddHours(1));

        Assert.Equal("createdAtUtc", Assert.Throws<ArgumentException>(() =>
            new Product(ProductId(1), "RF-001", "Bottle", null, 0m, unspecified)).ParamName);
        Assert.Equal("updatedAtUtc", Assert.Throws<ArgumentException>(() =>
            product.SetUnitPrice(0m, unspecified)).ParamName);
        Assert.Equal("updatedAtUtc", Assert.Throws<ArgumentException>(() =>
            product.UpdateDetails("Travel Bottle", null, CreatedAt)).ParamName);
    }

    private static Product CreateProduct(decimal unitPrice = 19.99m, string sku = "RF-001") =>
        new(ProductId(1), sku, "Bottle", null, unitPrice, CreatedAt);
}
