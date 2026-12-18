using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RetailFlow.Domain.Orders;
using RetailFlow.Infrastructure.Persistence.Entities;

namespace RetailFlow.Infrastructure.Persistence.Configurations;

internal sealed class OrderAnalyticsRowConfiguration : IEntityTypeConfiguration<OrderAnalyticsRow>
{
    public void Configure(EntityTypeBuilder<OrderAnalyticsRow> builder)
    {
        builder.ToTable("order_analytics", table =>
        {
            table.HasCheckConstraint("ck_order_analytics_status", "status IN ('reserved', 'confirmed', 'cancelled', 'expired')");
            table.HasCheckConstraint("ck_order_analytics_times", "state_changed_at >= created_at");
            table.HasCheckConstraint("ck_order_analytics_sales", "completed_sales_amount >= 0 AND (status = 'confirmed' OR completed_sales_amount = 0)");
        });
        builder.HasKey(row => new { row.OrderId, row.StoreId }).HasName("pk_order_analytics");
        builder.Property(row => row.OrderId).HasColumnName("order_id").ValueGeneratedNever();
        builder.Property(row => row.StoreId).HasColumnName("store_id");
        builder.Property(row => row.Status).HasColumnName("status").HasMaxLength(16)
            .HasConversion(status => status.ToString().ToLowerInvariant(), status => Enum.Parse<OrderStatus>(status, true));
        builder.Property(row => row.CreatedAtUtc).HasColumnName("created_at").HasColumnType("timestamp with time zone");
        builder.Property(row => row.StateChangedAtUtc).HasColumnName("state_changed_at").HasColumnType("timestamp with time zone");
        builder.Property(row => row.CompletedSalesAmount).HasColumnName("completed_sales_amount").HasPrecision(18, 2);
        builder.Property(row => row.LastEventId).HasColumnName("last_event_id");
        builder.HasOne<Order>().WithMany().HasPrincipalKey(order => new { order.Id, order.StoreId })
            .HasForeignKey(row => new { row.OrderId, row.StoreId }).OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_order_analytics_orders");
        builder.HasIndex(row => new { row.StoreId, row.CreatedAtUtc }).HasDatabaseName("ix_order_analytics_store_created");
        builder.HasIndex(row => new { row.StoreId, row.StateChangedAtUtc })
            .HasDatabaseName("ix_order_analytics_store_confirmed").HasFilter("status = 'confirmed'");
    }
}
