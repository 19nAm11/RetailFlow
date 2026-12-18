namespace RetailFlow.Infrastructure.Configuration;

public sealed class RedisOptions
{
    public const string SectionName = "Redis";

    public bool Enabled { get; set; }
    public string ConnectionString { get; set; } = string.Empty;

    public string CatalogNamespace { get; set; } = string.Empty;
}
