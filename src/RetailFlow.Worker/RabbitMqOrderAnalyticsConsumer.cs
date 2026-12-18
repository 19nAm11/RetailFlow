using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Messaging;

namespace RetailFlow.Worker;

public sealed class RabbitMqOrderAnalyticsConsumer(IOptions<MessagingOptions> options, IServiceProviderIsService services,
    IServiceScopeFactory scopes, MessagingMetrics metrics, ILogger<RabbitMqOrderAnalyticsConsumer> logger)
    : RabbitMqEventConsumer<OrderAnalyticsEventHandler>(options, services, scopes, metrics, logger,
        RabbitMqTopology.OrderAnalyticsQueue, "retailflow-order-analytics-consumer");
