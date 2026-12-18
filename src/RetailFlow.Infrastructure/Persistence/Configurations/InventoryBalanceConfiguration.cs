using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RetailFlow.Domain.Catalog;
using RetailFlow.Domain.Inventory;
using RetailFlow.Domain.Stores;

namespace RetailFlow.Infrastructure.Persistence.Configurations;

internal sealed class InventoryBalanceConfiguration : IEntityTypeConfiguration<InventoryBalance>
{
    public void Configure(EntityTypeBuilder<InventoryBalance> builder)
    {
        builder.ToTable("inventory", table =>
        {
            table.HasCheckConstraint("ck_inventory_on_hand_nonnegative", "on_hand >= 0");
            table.HasCheckConstraint("ck_inventory_reserved_nonnegative", "reserved >= 0");
            table.HasCheckConstraint("ck_inventory_reserved_within_on_hand", "reserved <= on_hand");
            table.HasCheckConstraint("ck_inventory_reorder_threshold_nonnegative", "reorder_threshold >= 0");
        });
        builder.HasKey(balance => new { balance.StoreId, balance.ProductId }).HasName("pk_inventory");

        builder.Property(balance => balance.StoreId).HasColumnName("store_id");
        builder.Property(balance => balance.ProductId).HasColumnName("product_id");
        builder.Property(balance => balance.OnHand).HasColumnName("on_hand").HasDefaultValue(0).IsConcurrencyToken();
        builder.Property(balance => balance.Reserved).HasColumnName("reserved").HasDefaultValue(0).IsConcurrencyToken();
        builder.Property(balance => balance.ReorderThreshold).HasColumnName("reorder_threshold").HasDefaultValue(0);
        builder.Property(balance => balance.UpdatedAtUtc).HasColumnName("updated_at").HasColumnType("timestamp with time zone").IsConcurrencyToken();
        builder.Ignore(balance => balance.Available);

        builder.HasOne<Store>().WithMany().HasForeignKey(balance => balance.StoreId)
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_inventory_stores");
        builder.HasOne<Product>().WithMany().HasForeignKey(balance => balance.ProductId)
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_inventory_products");

        builder.HasIndex(balance => balance.ProductId).HasDatabaseName("ix_inventory_product_id");
    }
}
