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

    public static bool TryReadUtc(string? value, out DateTimeOffset timestamp)
    {
        timestamp = default;
        if (value is null)
        {
            return false;
        }

        // Optional F digits in TryParseExact also accept a bare decimal point.
        var utc = value.AsSpan();
        if (value.EndsWith('Z'))
        {
            utc = utc[..^1];
        }
        else if (value.EndsWith("+00:00", StringComparison.Ordinal) || value.EndsWith("-00:00", StringComparison.Ordinal))
        {
            utc = utc[..^6];
        }
        else
        {
            return false;
        }

        if (utc.Length != 19 && (utc.Length is < 21 or > 26 || utc[19] != '.' || utc[20..].ContainsAnyExceptInRange('0', '9')))
        {
            return false;
        }

        return DateTimeOffset.TryParseExact(utc, "yyyy-MM-dd'T'HH:mm:ss.FFFFFF",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out timestamp);
    }
}
