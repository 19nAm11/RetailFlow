using Microsoft.EntityFrameworkCore;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Persistence.Entities;

namespace RetailFlow.Infrastructure.Persistence;

public sealed class RetailFlowDbContext(DbContextOptions<RetailFlowDbContext> options) : DbContext(options)
{
    internal const string Schema = "retailflow";

    public DbSet<Store> Stores => Set<Store>();
    public DbSet<Product> Products => Set<Product>();
    public DbSet<InventoryBalance> Inventory => Set<InventoryBalance>();
    public DbSet<InventoryMovement> InventoryMovements => Set<InventoryMovement>();
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<OrderAnalyticsRow> OrderAnalytics => Set<OrderAnalyticsRow>();
    public DbSet<AnalyticsRebuildRun> AnalyticsRebuildRuns => Set<AnalyticsRebuildRun>();
    public DbSet<OrderEvent> OrderEvents => Set<OrderEvent>();
    public DbSet<StockReservation> StockReservations => Set<StockReservation>();
    public DbSet<OutboxEvent> OutboxEvents => Set<OutboxEvent>();
    public DbSet<ProcessedMessage> ProcessedMessages => Set<ProcessedMessage>();
    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();
    public DbSet<UserAccount> UserAccounts => Set<UserAccount>();
    public DbSet<PendingAccess> PendingAccess => Set<PendingAccess>();
    public DbSet<StoreMembership> StoreMemberships => Set<StoreMembership>();
    public DbSet<AccessAuditEntry> AccessAudit => Set<AccessAuditEntry>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(RetailFlowDbContext).Assembly);
        modelBuilder.Entity<PendingAccess>(builder =>
        {
            builder.ToTable("pending_user_access");
            builder.HasKey(row => row.UserId).HasName("pk_pending_user_access");
            builder.Property(row => row.UserId).HasColumnName("user_id").ValueGeneratedNever();
            builder.HasOne<UserAccount>().WithOne().HasForeignKey<PendingAccess>(row => row.UserId)
                .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_pending_user_access_users");
        });
    }
}
