namespace RetailFlow.Infrastructure.Observability;

// Stable operational identifiers. The console uses these names instead of rendering log messages.
public enum LogCode
{
    HostFailed = 9000,

    RequestCompleted = 1000,

    RequestFailed = 1001,

    StoreCreated = 1100,
    StoreUpdated = 1101,

    ProductCreated = 1102,
    ProductUpdated = 1103,

    CacheOperationFailed = 1110,
    CacheCloseFailed = 1111,

    OrderCreated = 1120,
    OrderReplayed = 1121,
    OrderConfirmed = 1122,
    OrderCancelled = 1123,
    InventoryAdjusted = 1124,

    ReadinessFailed = 1200,

    ExpiryScanFailed = 2000,
    OrderExpired = 2001,
    ExpiryReconciliationRequired = 2002,
    ExpirySerializationFailed = 2003,
    OrderExpiryFailed = 2004,

    DispatchInterrupted = 2100,
    RetryBudgetExhausted = 2101,
    ClaimInactive = 2102,
    PublicationRetry = 2103,
    Published = 2104,
    ClaimLost = 2105,
    DeliveryFailed = 2106,

    ConsumerIdle = 2200,
    ConsumerConnectionFailed = 2201,
    ConsumerReconnecting = 2202,
    SettlementFailed = 2203,
    ConsumerStarted = 2204,
    SessionEnded = 2205,
    SubscriptionCancellationFailed = 2206,
    DeliveryRequeued = 2207,
    DeliveryRejected = 2208,
    HandlerFailed = 2209,
    AcknowledgementSent = 2210,

    TopologyVerified = 2220,
    TopologyFailed = 2221,

    OutboxSample = 2300,
    BacklogChanged = 2301,
    QuarantineChanged = 2302,
    DeadLetterSample = 2303,
    DeadLetterCountChanged = 2304,
    SampleRecovered = 2305,
    SampleFailed = 2306,

    RecoveryStarted = 2400,
    OutboxReleased = 2401,
    ReplayConfirmed = 2402,
    RecoveryInterrupted = 2403,

    RecoveryCommandFailed = 2410,

    RebuildStarted = 2500,
    RebuildInconsistent = 2501,
    RebuildCompleted = 2502,
    RebuildInterrupted = 2503,
}
