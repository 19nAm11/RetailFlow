using System.Globalization;

namespace RetailFlow.Api.Http;

internal static class QueryTimestamp
{
    public static DateTime? ReadUtc(string? value, string field, IQueryCollection query, Dictionary<string, string[]> errors)
    {
        if (!query.ContainsKey(field))
        {
            return null;
        }

        if (TryReadUtc(value, out var timestamp))
        {
            return timestamp.UtcDateTime;
        }

        errors[field] = ["Supply an ISO 8601 timestamp in UTC with seconds and up to six fractional digits."];
        return null;
    }

    public static bool TryReadUtc(string? value, out DateTimeOffset timestamp) =>
        DateTimeOffset.TryParseExact(value, ["yyyy-MM-dd'T'HH:mm:ss.FFFFFF'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFzzz"],
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out timestamp) && timestamp.Offset == TimeSpan.Zero;
}
