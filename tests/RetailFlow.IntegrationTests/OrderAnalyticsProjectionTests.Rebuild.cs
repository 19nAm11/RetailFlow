using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Orders;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Worker;
using Xunit;

namespace RetailFlow.IntegrationTests;

public sealed partial class OrderAnalyticsProjectionTests
{
    [Fact]
    public Task RebuildRepairsMissingAndIncorrectRowsAndKeepsConsumerReceipts() =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var orders = await SeedOrdersAsync(db, options, ct);
            var handler = new OrderAnalyticsEventHandler(new PostgresProcessedMessages(options));
            var confirmation = await ReadEventAsync(db, orders.Confirmed, OrderConfirmed.EventType, ct);
            await DeliverAsync(handler, confirmation, ct);
            await db.Database.ExecuteSqlRawAsync("UPDATE retailflow.order_analytics SET completed_sales_amount = 1", ct);
            var envelopeCount = await db.OutboxEvents.CountAsync(ct);
            var movementCount = await db.InventoryMovements.CountAsync(ct);

            var rebuild = new PostgresAnalyticsRebuild(db);
            var check = await rebuild.RunAsync(Guid.NewGuid(), null, ct);
            Assert.True(check.Consistent);
            Assert.False(check.Applied);
            Assert.Equal(4, check.ProjectionDifferences);
            Assert.Equal(1m, await db.OrderAnalytics.Select(row => row.CompletedSalesAmount).SingleAsync(ct));
            Assert.Empty(await db.AnalyticsRebuildRuns.ToListAsync(ct));

            var request = RebuildRequest(db);
            var applied = await rebuild.RunAsync(Guid.NewGuid(), request, ct);
            Assert.True(applied.Applied);
            Assert.Equal(4, applied.Orders);
            Assert.Equal(1, applied.ConfirmedOrders);
            Assert.Equal(24.68m, decimal.Parse(applied.CompletedSalesUsd, CultureInfo.InvariantCulture));
            Assert.Equal(2, applied.InventoryRows);
            Assert.Equal(0, applied.MissingEventIds);
            Assert.Equal(0, applied.UnverifiedTerminalItems);
            await AssertProjectionMatchesOrdersAsync(db, ct);

            var rows = await db.OrderAnalytics.AsNoTracking().ToDictionaryAsync(row => row.OrderId, ct);
            Assert.Equal(OrderStatus.Reserved, rows[orders.Reserved].Status);
            Assert.Equal(OrderStatus.Confirmed, rows[orders.Confirmed].Status);
            Assert.Equal(OrderStatus.Cancelled, rows[orders.Cancelled].Status);
            Assert.Equal(OrderStatus.Expired, rows[orders.Expired].Status);
            Assert.Equal(confirmation.OccurredAt, rows[orders.Confirmed].StateChangedAtUtc);
            Assert.Equal(24.68m, rows.Values.Sum(row => row.CompletedSalesAmount));
            Assert.Equal(envelopeCount, await db.OutboxEvents.CountAsync(ct));
            Assert.Equal(movementCount, await db.InventoryMovements.CountAsync(ct));
            Assert.Equal(confirmation.EventId, await db.ProcessedMessages.Select(row => row.EventId).SingleAsync(ct));

            await DeliverAsync(handler, await ReadEventAsync(db, orders.Confirmed, OrderReserved.EventType, ct), ct);
            await DeliverAsync(handler, confirmation, ct);
            var repeat = await rebuild.RunAsync(Guid.NewGuid(), request, ct);
            Assert.True(repeat.Applied);
            Assert.Equal(0, repeat.ProjectionDifferences);
            Assert.Equal(2, await db.ProcessedMessages.CountAsync(ct));
            await AssertProjectionMatchesOrdersAsync(db, ct);

            var audit = await db.AnalyticsRebuildRuns.SingleAsync(row => row.RunId == applied.RunId, ct);
            Assert.Equal(request.Ticket, audit.Ticket);
            Assert.Equal(request.OperatorName, audit.OperatorName);
            Assert.True(audit.CompletedAtUtc >= audit.SnapshotAtUtc);
            Assert.Equal(applied, JsonSerializer.Deserialize<AnalyticsRebuildReport>(audit.Report));
            var rejected = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlRawAsync(
                "DELETE FROM retailflow.analytics_rebuild_runs", ct));
            Assert.Equal(PostgresErrorCodes.CheckViolation, rejected.SqlState);
            Assert.Equal(2, await db.AnalyticsRebuildRuns.CountAsync(ct));
        });

    [Fact]
    public Task RebuildRejectsBusinessDiscrepanciesBeforePublishing() =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            var orders = await SeedOrdersAsync(db, options, ct);
            await db.Database.ExecuteSqlRawAsync("UPDATE retailflow.inventory SET reserved = 0 WHERE reserved > 0", ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                ALTER TABLE retailflow.orders DISABLE TRIGGER tr_orders_preserve_lifecycle;
                UPDATE retailflow.orders SET total_amount = 1 WHERE id = {orders.Confirmed};
                ALTER TABLE retailflow.orders ENABLE TRIGGER tr_orders_preserve_lifecycle;
                ALTER TABLE retailflow.stock_reservations DISABLE TRIGGER tr_stock_reservations_immutable;
                DELETE FROM retailflow.stock_reservations WHERE order_id = {orders.Reserved};
                ALTER TABLE retailflow.stock_reservations ENABLE TRIGGER tr_stock_reservations_immutable;
                ALTER TABLE retailflow.inventory_movements DISABLE TRIGGER tr_inventory_movements_append_only;
                DELETE FROM retailflow.inventory_movements WHERE order_id = {orders.Confirmed} AND kind = 'confirm';
                UPDATE retailflow.inventory_movements SET occurred_at = occurred_at + interval '1 second'
                WHERE order_id = {orders.Cancelled} AND kind = 'release';
                ALTER TABLE retailflow.inventory_movements ENABLE TRIGGER tr_inventory_movements_append_only;
                """, ct);

            var report = await new PostgresAnalyticsRebuild(db).RunAsync(Guid.NewGuid(), RebuildRequest(db), ct);
            Assert.False(report.Consistent);
            Assert.False(report.Applied);
            Assert.Equal(1, report.OrderMismatches);
            Assert.Equal(1, report.InventoryMismatches);
            Assert.Equal(1, report.MissingActiveReservations);
            Assert.Equal(1, report.MissingTerminalMovements);
            Assert.Equal(1, report.TerminalMovementMismatches);
            Assert.Empty(await db.OrderAnalytics.ToListAsync(ct));
            Assert.Empty(await db.AnalyticsRebuildRuns.ToListAsync(ct));
        });

    [Fact]
    public Task RebuildRollsBackProjectionChangesWhenTheAuditInsertFails() =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await SeedOrdersAsync(db, options, ct);
            var rebuild = new PostgresAnalyticsRebuild(db);
            var request = RebuildRequest(db);
            var runId = Guid.NewGuid();
            Assert.True((await rebuild.RunAsync(runId, request, ct)).Applied);

            await db.Database.ExecuteSqlRawAsync("UPDATE retailflow.order_analytics SET completed_sales_amount = 1 WHERE status = 'confirmed'", ct);
            var failed = await Assert.ThrowsAsync<PostgresException>(() => rebuild.RunAsync(runId, request, ct));
            Assert.Equal("pk_analytics_rebuild_runs", failed.ConstraintName);
            Assert.Equal(1m, await db.OrderAnalytics.Where(row => row.Status == OrderStatus.Confirmed)
                .Select(row => row.CompletedSalesAmount).SingleAsync(ct));
            Assert.Equal(1, await db.AnalyticsRebuildRuns.CountAsync(ct));
        });

    [Fact]
    public Task ApplyWaitsForProjectionWritersBeforeTakingItsSnapshot() =>
        database.RunAsync(async (options, ct) =>
        {
            await using var db = new RetailFlowDbContext(options);
            await SeedOrdersAsync(db, options, ct);
            var rebuild = new PostgresAnalyticsRebuild(db);
            var request = RebuildRequest(db);
            Assert.True((await rebuild.RunAsync(Guid.NewGuid(), request, ct)).Applied);

            await using var writer = new RetailFlowDbContext(options);
            await using var transaction = await writer.Database.BeginTransactionAsync(ct);
            await writer.Database.ExecuteSqlRawAsync("UPDATE retailflow.order_analytics SET completed_sales_amount = 1 WHERE status = 'confirmed'", ct);
            Assert.Equal(0, (await rebuild.RunAsync(Guid.NewGuid(), null, ct)).ProjectionDifferences);

            var apply = rebuild.RunAsync(Guid.NewGuid(), request, ct);
            await using var observer = new RetailFlowDbContext(options);
            await PostgreSqlTestDatabase.WaitForBlockedStatementsAsync(observer, "LOCK TABLE retailflow.order_analytics", ct);
            await transaction.CommitAsync(ct);

            Assert.Equal(1, (await apply).ProjectionDifferences);
            Assert.Equal(24.68m, await db.OrderAnalytics.SumAsync(row => row.CompletedSalesAmount, ct));
        });

    private static AnalyticsRebuildRequest RebuildRequest(RetailFlowDbContext db) =>
        new(db.Database.GetDbConnection().Database, "test-operator", "CHG-1042");
}
