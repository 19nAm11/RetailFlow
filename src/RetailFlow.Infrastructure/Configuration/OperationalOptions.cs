namespace RetailFlow.Infrastructure.Configuration;

public sealed class OperationalOptions
{
    public const string SectionName = "Operations";

    public int ReservationLifetimeMinutes { get; set; } = 15;

    public int ExpiryPollIntervalSeconds { get; set; } = 5;

    public int ExpiryBatchSize { get; set; } = 50;

    public int OutboxBatchSize { get; set; } = 50;

    public int OutboxPollIntervalSeconds { get; set; } = 1;

    public int OutboxMaxAttempts { get; set; } = 10;
}
