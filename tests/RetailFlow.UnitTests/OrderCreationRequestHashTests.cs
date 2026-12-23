using RetailFlow.Application.Orders;
using Xunit;
using static RetailFlow.Tests.Shared.RetailFixture;

namespace RetailFlow.UnitTests;

public sealed class OrderCreationRequestHashTests
{
    [Fact]
    public void LineOrderDoesNotChangeTheHashButProductAndQuantityDo()
    {
        var first = ProductId(1);
        var second = ProductId(2);
        var original = OrderCreationRequestHash.Compute([(first, 2), (second, 5)]);

        Assert.Equal(32, original.Length);
        Assert.Equal(original, OrderCreationRequestHash.Compute([(second, 5), (first, 2)]));
        Assert.False(original.SequenceEqual(OrderCreationRequestHash.Compute([(first, 3), (second, 5)])));
        Assert.False(original.SequenceEqual(OrderCreationRequestHash.Compute([(first, 2), (ProductId(3), 5)])));
    }

    [Fact]
    public void InvalidCartsDoNotProduceAHash()
    {
        var productId = ProductId(1);

        Assert.Throws<ArgumentException>(() => OrderCreationRequestHash.Compute([]));
        Assert.Throws<ArgumentException>(() => OrderCreationRequestHash.Compute([(productId, 1), (productId, 2)]));
        Assert.Throws<ArgumentException>(() => OrderCreationRequestHash.Compute([(productId, 0)]));
        Assert.Throws<ArgumentException>(() => OrderCreationRequestHash.Compute([(Guid.Empty, 1)]));
        Assert.Throws<ArgumentException>(() => OrderCreationRequestHash.Compute(
            Enumerable.Range(1, OrderCreationRequestHash.MaxLines + 1).Select(i => (ProductId(i), 1))));
    }
}
