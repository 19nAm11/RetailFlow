namespace RetailFlow.Infrastructure.Configuration;

public sealed class MessagingOptions
{
    public const string SectionName = "Messaging";

    public string ConnectionUri { get; set; } = string.Empty;

    public int ConsumerPrefetch { get; set; } = 10;

    public static string ConnectionUriError(bool hosted) => hosted
        ? "Messaging:ConnectionUri requires AMQPS, a broker host, a non-guest login and password, and an explicit non-default virtual host."
        : "Messaging:ConnectionUri must be an absolute AMQP or AMQPS URI with a host, a valid port, and no query or fragment.";

    public static bool IsValidConnectionUri(string? value, bool hosted)
    {
        if (string.IsNullOrEmpty(value) || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("amqp" or "amqps") ||
            value != value.Trim() || string.IsNullOrEmpty(uri.Host) || uri.Port == 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            uri.AbsolutePath.Length > 1 && uri.AbsolutePath.AsSpan(1).Contains('/'))
        {
            return false;
        }

        var login = uri.UserInfo.Split(':', 2);
        var path = uri.AbsolutePath;
        return !hosted || uri.Scheme == "amqps" && !uri.IsLoopback &&
            login.Length == 2 && login[0].Length > 0 && login[1].Length > 0 &&
            !string.Equals(Uri.UnescapeDataString(login[0]), "guest", StringComparison.OrdinalIgnoreCase) &&
            path.Length > 1 && Uri.UnescapeDataString(path[1..]) != "/";
    }
}
