using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Messaging;

namespace RetailFlow.Worker;

public sealed class RabbitMqAuditConsumer(IOptions<MessagingOptions> options, IServiceProviderIsService services,
    IServiceScopeFactory scopes, MessagingMetrics metrics, ILogger<RabbitMqAuditConsumer> logger)
    : RabbitMqEventConsumer<IAuditEventHandler>(options, services, scopes, metrics, logger, RabbitMqTopology.AuditQueue, "retailflow-audit-consumer");
