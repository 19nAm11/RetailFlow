using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Orders;
using Xunit;

namespace RetailFlow.UnitTests;

public sealed class OrderItemTests
{
    public static TheoryData<decimal> InvalidPrices => new() { -0.01m, 1.001m, 1.005m, 1.015m, Product.MaxUnitPrice + 0.01m };

    [Theory]
    [MemberData(nameof(InvalidPrices))]
    public void ItemRejectsInvalidUnitPrice(decimal unitPrice)
    {
        Assert.Equal("unitPrice", Assert.Throws<ArgumentOutOfRangeException>(() =>
            new OrderItem(Guid.NewGuid(), 1, unitPrice)).ParamName);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ItemRequiresPositiveQuantity(int quantity)
    {
        Assert.Equal("quantity", Assert.Throws<ArgumentOutOfRangeException>(() =>
            new OrderItem(Guid.NewGuid(), quantity, 1m)).ParamName);
    }

    [Fact]
    public void ItemRequiresAnIdentifiedProductAndABoundedLineTotal()
    {
        Assert.Equal("productId", Assert.Throws<ArgumentException>(() => new OrderItem(Guid.Empty, 1, 1m)).ParamName);
        Assert.Equal("quantity", Assert.Throws<ArgumentOutOfRangeException>(() =>
            new OrderItem(Guid.NewGuid(), int.MaxValue, Product.MaxUnitPrice)).ParamName);
    }
}
