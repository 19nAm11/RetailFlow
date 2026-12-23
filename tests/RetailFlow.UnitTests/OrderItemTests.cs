using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Orders;
using Xunit;
using static RetailFlow.Tests.Shared.RetailFixture;

namespace RetailFlow.UnitTests;

public sealed class OrderItemTests
{
    public static TheoryData<decimal> InvalidPrices => new() { -0.01m, 1.001m, 1.005m, 1.015m, Product.MaxUnitPrice + 0.01m };

    public static TheoryData<decimal, int, decimal> ExactLineTotals => new()
    {
        { 0m, int.MaxValue, 0m },
        { 0.01m, int.MaxValue, 21_474_836.47m },
        { 12.3400m, 3, 37.02m },
        { 9_999_999_999.99m, 1_000_000, 9_999_999_999_990_000m }
    };

    [Theory]
    [MemberData(nameof(ExactLineTotals))]
    public void LineTotalPreservesWholeCentsAcrossSupportedQuantities(decimal price, int quantity, decimal expected)
    {
        var item = new OrderItem(ProductId(1), quantity, price);

        Assert.Equal(price, item.UnitPrice);
        Assert.Equal(expected, item.LineTotal);
    }

    [Theory]
    [MemberData(nameof(InvalidPrices))]
    public void ItemRejectsInvalidUnitPrice(decimal unitPrice)
    {
        Assert.Equal("unitPrice", Assert.Throws<ArgumentOutOfRangeException>(() =>
            new OrderItem(ProductId(1), 1, unitPrice)).ParamName);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void ItemRequiresPositiveQuantity(int quantity)
    {
        Assert.Equal("quantity", Assert.Throws<ArgumentOutOfRangeException>(() =>
            new OrderItem(ProductId(1), quantity, 1m)).ParamName);
    }

    [Fact]
    public void ItemRequiresAnIdentifiedProductAndABoundedLineTotal()
    {
        Assert.Equal("productId", Assert.Throws<ArgumentException>(() => new OrderItem(Guid.Empty, 1, 1m)).ParamName);
        Assert.Equal("quantity", Assert.Throws<ArgumentOutOfRangeException>(() =>
            new OrderItem(ProductId(1), int.MaxValue, Product.MaxUnitPrice)).ParamName);
    }
}
