using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;

namespace RetailFlow.Infrastructure.Persistence.Configurations;

internal sealed class StockReservationConfiguration : IEntityTypeConfiguration<StockReservation>
{
    public void Configure(EntityTypeBuilder<StockReservation> builder)
    {
        builder.ToTable("stock_reservations", table =>
        {
            table.HasTrigger("tr_stock_reservations_pending_order");
            table.HasTrigger("tr_stock_reservations_immutable");
            table.HasTrigger("tr_stock_reservations_require_active_product");
        });
        builder.HasKey(reservation => new { reservation.OrderId, reservation.ProductId }).HasName("pk_stock_reservations");
        builder.Property(reservation => reservation.OrderId).HasColumnName("order_id");
        builder.Property(reservation => reservation.StoreId).HasColumnName("store_id");
        builder.Property(reservation => reservation.ProductId).HasColumnName("product_id");
        builder.Ignore(reservation => reservation.Quantity);
        builder.Ignore(reservation => reservation.ReservedAtUtc);
        builder.Ignore(reservation => reservation.ExpiresAtUtc);
        builder.Ignore(reservation => reservation.ClosedAtUtc);
        builder.Ignore(reservation => reservation.State);

        builder.HasOne(reservation => reservation.Order).WithMany()
            .HasPrincipalKey(order => new { order.Id, order.StoreId })
            .HasForeignKey(reservation => new { reservation.OrderId, reservation.StoreId })
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_stock_reservations_orders");
        builder.HasOne(reservation => reservation.Item).WithMany()
            .HasPrincipalKey("OrderId", "StoreId", nameof(OrderItem.ProductId))
            .HasForeignKey(reservation => new { reservation.OrderId, reservation.StoreId, reservation.ProductId })
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_stock_reservations_order_items");
        builder.HasOne<InventoryBalance>().WithMany()
            .HasForeignKey(reservation => new { reservation.StoreId, reservation.ProductId })
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_stock_reservations_inventory");
        builder.Navigation(reservation => reservation.Order).AutoInclude();
        builder.Navigation(reservation => reservation.Item).AutoInclude();
        builder.HasIndex(reservation => new { reservation.OrderId, reservation.StoreId, reservation.ProductId })
            .HasDatabaseName("ix_stock_reservations_order_item");
        builder.HasIndex(reservation => new { reservation.StoreId, reservation.ProductId })
            .HasDatabaseName("ix_stock_reservations_inventory");
    }
}
