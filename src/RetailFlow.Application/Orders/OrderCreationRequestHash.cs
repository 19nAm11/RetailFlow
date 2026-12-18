using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace RetailFlow.Application.Orders;

public static class OrderCreationRequestHash
{
    public const string Operation = "orders.create";
    public const int MaxLines = OrderCart.MaxLines;

    public static byte[] Compute(IEnumerable<(Guid ProductId, int Quantity)> lines)
    {
        var canonical = new StringBuilder().Append(Operation).Append(":v1\n");
        foreach (var (productId, quantity) in OrderCart.Normalize(lines))
        {
            canonical.Append(productId.ToString("N")).Append(':')
                .Append(quantity.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        return SHA256.HashData(Encoding.ASCII.GetBytes(canonical.ToString()));
    }
}
