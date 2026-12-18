using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Orders;

namespace RetailFlow.Infrastructure.Persistence.Configurations;

internal sealed class OrderItemConfiguration : IEntityTypeConfiguration<OrderItem>
{
    public void Configure(EntityTypeBuilder<OrderItem> builder)
    {
        builder.ToTable("order_items", table =>
        {
            table.HasTrigger("tr_order_items_immutable");
            table.HasTrigger("tr_order_items_require_active_product");
            table.HasCheckConstraint("ck_order_items_quantity", "quantity > 0");
            table.HasCheckConstraint("ck_order_items_unit_price", FormattableString.Invariant(
                $"unit_price BETWEEN 0 AND {Product.MaxUnitPrice} AND unit_price = trunc(unit_price, {Product.UnitPriceScale})"));
            table.HasCheckConstraint("ck_order_items_line_total", FormattableString.Invariant(
                $"quantity * unit_price <= {Order.MaxTotalAmount}"));
        });

        builder.Property<Guid>("OrderId").HasColumnName("order_id");
        builder.Property<Guid>("StoreId").HasColumnName("store_id");
        builder.Property(item => item.ProductId).HasColumnName("product_id");
        builder.Property(item => item.Quantity).HasColumnName("quantity");
        builder.Property(item => item.UnitPrice).HasColumnName("unit_price").HasColumnType("numeric");
        builder.Ignore(item => item.LineTotal);
        builder.HasKey("OrderId", nameof(OrderItem.ProductId)).HasName("pk_order_items");
        builder.HasAlternateKey("OrderId", "StoreId", nameof(OrderItem.ProductId)).HasName("uq_order_items_store");

        builder.HasOne<InventoryBalance>().WithMany().HasForeignKey("StoreId", nameof(OrderItem.ProductId))
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_order_items_inventory");
        builder.HasMany<InventoryMovement>().WithOne().HasPrincipalKey("OrderId", "StoreId", nameof(OrderItem.ProductId))
            .HasForeignKey(movement => new { movement.OrderId, movement.StoreId, movement.ProductId })
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_inventory_movements_order_item");
        builder.HasIndex("StoreId", nameof(OrderItem.ProductId)).HasDatabaseName("ix_order_items_inventory");
    }
}
