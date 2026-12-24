using System.Text.RegularExpressions;

namespace RetailFlow.IntegrationTests;

// Only accept literal, digest-pinned image lines from the checked-in Compose files.
// Do not load .env, expand variables or depend on a developer's Compose project.
internal static class TestImages
{
    public static readonly string Postgres = Read("compose.yaml", "postgres");
    public static readonly string Redis = Read("compose.yaml", "redis");
    public static readonly string RabbitMq = Read("compose.yaml", "rabbitmq");
    public static readonly string Keycloak = Read("compose.local-auth.yaml", "quay.io/keycloak/keycloak");

    private static string Read(string file, string repository)
    {
        using var reader = new StreamReader(typeof(TestImages).Assembly.GetManifestResourceStream(file)!);
        var pattern = $@"(?m)^    image: ({Regex.Escape(repository)}:[\w.-]+@sha256:[0-9a-f]{{64}})\r?$";
        return Regex.Matches(reader.ReadToEnd(), pattern).Single().Groups[1].Value;
    }
}
