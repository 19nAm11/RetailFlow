using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace RetailFlow.Api.Http;

internal class ListCursor<TScope, TPosition>(IDataProtectionProvider provider, string purpose, int maxCursorLength = 2048)
    where TScope : class
    where TPosition : class
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);
    private readonly ITimeLimitedDataProtector _protector = provider.CreateProtector(purpose).ToTimeLimitedDataProtector();

    public string Encode(TScope scope, TPosition position) =>
        _protector.Protect(JsonSerializer.Serialize(new Payload(scope, position)), Lifetime);

    public TPosition? Decode(string cursor, TScope scope)
    {
        if (string.IsNullOrWhiteSpace(cursor) || cursor.Length > maxCursorLength)
        {
            return null;
        }

        try
        {
            var payload = JsonSerializer.Deserialize<Payload>(_protector.Unprotect(cursor));
            return payload is not null && EqualityComparer<TScope>.Default.Equals(payload.Scope, scope) ? payload.Position : null;
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or JsonException)
        {
            return null;
        }
    }

    private sealed record Payload(TScope Scope, TPosition Position);
}
