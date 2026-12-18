using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RetailFlow.Application.Events;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Persistence;

namespace RetailFlow.Worker;

public sealed class OrderExpiryWorker(IServiceScopeFactory scopes, IOptions<OperationalOptions> options,
    ILogger<OrderExpiryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        var pollInterval = TimeSpan.FromSeconds(settings.ExpiryPollIntervalSeconds);
        (DateTime CutoffUtc, OrderExpiryCandidate After)? sweep = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                sweep = await ProcessBatchAsync(sweep, settings.ExpiryBatchSize, stoppingToken);
            }
            catch (Exception exception) when (IsDatabaseFailure(exception))
            {
                logger.LogWarning(exception, "Could not find expired orders. The next poll will retry.");
            }

            await Task.Delay(pollInterval, stoppingToken);
        }
    }

    private async Task<(DateTime CutoffUtc, OrderExpiryCandidate After)?> ProcessBatchAsync(
        (DateTime CutoffUtc, OrderExpiryCandidate After)? sweep, int limit, CancellationToken stoppingToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var orders = scope.ServiceProvider.GetRequiredService<PostgresOrderClosure>();
        // New deadlines wait for the next sweep so they cannot keep a skipped order behind the cursor indefinitely.
        var cutoff = sweep?.CutoffUtc ?? await orders.ReadExpiryCutoffAsync(stoppingToken);
        var dueOrders = await orders.FindDueOrdersAsync(cutoff, sweep?.After, limit, stoppingToken);
        foreach (var candidate in dueOrders)
        {
            stoppingToken.ThrowIfCancellationRequested();
            try
            {
                var outcome = await orders.ExpireAsync(candidate, stoppingToken);
                if (outcome == OrderClosureOutcome.Closed)
                {
                    logger.LogInformation("Expired order {OrderId} at store {StoreId}", candidate.OrderId, candidate.StoreId);
                }
                else if (outcome is OrderClosureOutcome.InsufficientStock or OrderClosureOutcome.ReservationConflict)
                {
                    logger.LogWarning("Expiry for order {OrderId} at store {StoreId} needs reconciliation. Outcome {Outcome}",
                        candidate.OrderId, candidate.StoreId, outcome);
                }
            }
            catch (IntegrationEventSerializationException)
            {
                logger.LogError("Could not serialize the expiry event for order {OrderId} at store {StoreId}",
                    candidate.OrderId, candidate.StoreId);
            }
            catch (Exception exception) when (IsDatabaseFailure(exception))
            {
                logger.LogWarning(exception, "Expiry failed for order {OrderId} at store {StoreId}",
                    candidate.OrderId, candidate.StoreId);
            }
        }

        // Revisit skipped and failed orders after scanning the remainder of the due queue.
        return dueOrders.Count == limit ? (cutoff, dueOrders[^1]) : null;
    }

    private static bool IsDatabaseFailure(Exception exception) =>
        exception is DbException or DbUpdateException or RetryLimitExceededException or OrderTransactionBusyException;
}
