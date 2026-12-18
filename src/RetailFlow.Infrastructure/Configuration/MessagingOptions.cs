namespace RetailFlow.Infrastructure.Configuration;

public sealed class MessagingOptions
{
    public const string SectionName = "Messaging";

    public string ConnectionUri { get; set; } = string.Empty;

    public int ConsumerPrefetch { get; set; } = 10;
}
