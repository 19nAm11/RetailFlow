using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Orders;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Persistence.Entities;

namespace RetailFlow.Infrastructure.Persistence.Configurations;

internal sealed class OrderConfiguration : IEntityTypeConfiguration<Order>
{
    public void Configure(EntityTypeBuilder<Order> builder)
    {
        builder.ToTable("orders", table =>
        {
            table.HasTrigger("tr_orders_preserve_lifecycle");
            table.HasTrigger("tr_orders_require_active_store_on_insert");
            table.HasTrigger("tr_orders_require_active_store_on_manual_close");
            table.HasCheckConstraint("ck_orders_id", "id <> '00000000-0000-0000-0000-000000000000'");
            table.HasCheckConstraint("ck_orders_expiry", "expires_at > created_at");
            table.HasCheckConstraint("ck_orders_currency", $"currency COLLATE \"C\" = '{Product.UsdCurrency}'");
            table.HasCheckConstraint("ck_orders_total", FormattableString.Invariant(
                $"total_amount BETWEEN 0 AND {Order.MaxTotalAmount} AND total_amount = trunc(total_amount, {Product.UnitPriceScale})"));
            table.HasCheckConstraint("ck_orders_lifecycle", """
                (status = 'pending' AND closed_at IS NULL AND closed_by_user_id IS NULL)
                OR (status IN ('confirmed', 'cancelled') AND closed_at IS NOT NULL AND closed_by_user_id IS NOT NULL
                    AND closed_at >= created_at AND closed_at < expires_at)
                OR (status = 'expired' AND closed_at IS NOT NULL AND closed_by_user_id IS NULL AND closed_at >= expires_at)
                """);
        });

        builder.HasKey(order => order.Id).HasName("pk_orders");
        builder.HasAlternateKey(order => new { order.Id, order.StoreId }).HasName("uq_orders_store");
        builder.HasAlternateKey(order => new { order.Id, order.StoreId, order.CreatedByUserId }).HasName("uq_orders_store_creator");
        builder.Property(order => order.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(order => order.StoreId).HasColumnName("store_id");
        builder.Property(order => order.CreatedByUserId).HasColumnName("created_by_user_id");
        // Existing rows and lifecycle triggers use pending for the reserved state.
        builder.Property(order => order.Status).HasColumnName("status").HasMaxLength(16).IsConcurrencyToken()
            .HasConversion(status => status == OrderStatus.Reserved ? "pending" : status.ToString().ToLowerInvariant(),
                status => status == "pending" ? OrderStatus.Reserved : Enum.Parse<OrderStatus>(status, true));
        builder.Property(order => order.TotalAmount).HasColumnName("total_amount").HasColumnType("numeric");
        builder.Property(order => order.Currency).HasColumnName("currency").HasMaxLength(Product.UsdCurrency.Length);
        builder.Property(order => order.CreatedAtUtc).HasColumnName("created_at").HasColumnType("timestamp with time zone");
        builder.Property(order => order.ExpiresAtUtc).HasColumnName("expires_at").HasColumnType("timestamp with time zone");
        builder.Property(order => order.ClosedAtUtc).HasColumnName("closed_at").HasColumnType("timestamp with time zone");
        builder.Property(order => order.ClosedByUserId).HasColumnName("closed_by_user_id");
        builder.Ignore(order => order.UpdatedAtUtc);

        builder.HasOne<Store>().WithMany().HasForeignKey(order => order.StoreId)
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_orders_stores");
        builder.HasOne<UserAccount>().WithMany().HasForeignKey(order => order.CreatedByUserId)
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_orders_created_by");
        builder.HasOne<UserAccount>().WithMany().HasForeignKey(order => order.ClosedByUserId)
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_orders_closed_by");
        builder.HasMany(order => order.Items).WithOne().HasPrincipalKey(order => new { order.Id, order.StoreId })
            .HasForeignKey("OrderId", "StoreId")
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_order_items_orders");
        builder.Navigation(order => order.Items).HasField("_items").UsePropertyAccessMode(PropertyAccessMode.Field).AutoInclude();

        builder.HasIndex(order => new { order.StoreId, order.CreatedAtUtc, order.Id })
            .IsDescending(false, true, true).HasDatabaseName("ix_orders_store_history");
        builder.HasIndex(order => new { order.StoreId, order.Status, order.CreatedAtUtc, order.Id })
            .IsDescending(false, false, true, true).HasDatabaseName("ix_orders_store_status_history");
        builder.HasIndex(order => new { order.StoreId, order.ClosedAtUtc }).HasFilter("status = 'confirmed'")
            .IncludeProperties(order => order.TotalAmount).HasDatabaseName("ix_orders_store_confirmed_sales");
        builder.HasIndex(order => order.CreatedByUserId).HasDatabaseName("ix_orders_created_by_user_id");
        builder.HasIndex(order => order.ClosedByUserId).HasDatabaseName("ix_orders_closed_by_user_id");
        builder.HasIndex(order => new { order.ExpiresAtUtc, order.Id }).HasFilter("status = 'pending'")
            .HasDatabaseName("ix_orders_pending_expiry");
    }
}
