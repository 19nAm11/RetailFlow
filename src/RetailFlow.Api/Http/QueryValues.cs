using System.Globalization;

namespace RetailFlow.Api.Http;

internal static class QueryValues
{
    public const int DefaultLimit = 25;
    public const int MaxLimit = 100;

    public static int ReadLimit(IQueryCollection query, string? value, Dictionary<string, string[]> errors,
        int defaultLimit = DefaultLimit)
    {
        if (!query.ContainsKey("limit"))
        {
            return defaultLimit;
        }

        if (value is { Length: >= 1 and <= 3 } && value.All(char.IsAsciiDigit) &&
            int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var limit) && limit is >= 1 and <= MaxLimit)
        {
            return limit;
        }

        errors["limit"] = [$"Use one to three digits representing an integer between 1 and {MaxLimit}."];
        return defaultLimit;
    }

    public static bool TryReadId(string? value, out Guid id)
    {
        id = Guid.Empty;
        return value is { Length: 36 } && Guid.TryParseExact(value, "D", out id) && id != Guid.Empty;
    }

    public static bool TryReadBoolean(string? value, out bool result)
    {
        result = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
        return result || string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
    }
}
