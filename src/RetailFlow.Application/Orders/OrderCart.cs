namespace RetailFlow.Application.Orders;

public static class OrderCart
{
    public const int MaxLines = 50;

    public static (Guid ProductId, int Quantity)[] Normalize(IEnumerable<(Guid ProductId, int Quantity)> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var sortedLines = lines.Take(MaxLines + 1).OrderBy(line => line.ProductId).ToArray();
        if (sortedLines.Length is < 1 or > MaxLines)
        {
            throw new ArgumentException($"An order requires between 1 and {MaxLines} lines.", nameof(lines));
        }

        var previousProductId = Guid.Empty;
        foreach (var (productId, quantity) in sortedLines)
        {
            if (productId == Guid.Empty || productId == previousProductId || quantity <= 0)
            {
                throw new ArgumentException("Each line requires a distinct product and a positive quantity.", nameof(lines));
            }

            previousProductId = productId;
        }

        return sortedLines;
    }
}
