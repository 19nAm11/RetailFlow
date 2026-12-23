using System.Security.Cryptography;
using System.Text;

namespace RetailFlow.IntegrationTests;

// Reproducible fixture keys only. Database names, signing keys and application-generated IDs stay unique.
internal static class SeedId
{
    public static Guid User(string issuer, string subject) => For($"user\0{issuer}\0{subject}");
    public static Guid Store(string code) => For($"store\0{code}");
    public static Guid Product(string sku) => For($"product\0{sku}");
    public static Guid Order(string label) => For($"order\0{label}");

    private static Guid For(string value) => new(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16));
}
