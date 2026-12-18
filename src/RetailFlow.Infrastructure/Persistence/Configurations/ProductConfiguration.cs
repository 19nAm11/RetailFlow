using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RetailFlow.Domain.Catalog;

namespace RetailFlow.Infrastructure.Persistence.Configurations;

internal sealed class ProductConfiguration : IEntityTypeConfiguration<Product>
{
    public void Configure(EntityTypeBuilder<Product> builder)
    {
        builder.ToTable("products", table =>
        {
            table.HasCheckConstraint("ck_products_id", "id <> '00000000-0000-0000-0000-000000000000'");
            table.HasCheckConstraint("ck_products_sku_canonical", "sku <> '' AND sku = upper(sku) AND sku !~ '^[[:space:]]|[[:space:]]$'");
            table.HasCheckConstraint("ck_products_name_nonblank", "name ~ '[^[:space:]]'");
            table.HasCheckConstraint("ck_products_currency_usd", $"currency COLLATE \"C\" = '{Product.UsdCurrency}'");
            table.HasCheckConstraint("ck_products_unit_price_valid", FormattableString.Invariant(
                $"unit_price BETWEEN 0 AND {Product.MaxUnitPrice} AND unit_price = trunc(unit_price, {Product.UnitPriceScale})"));
            table.HasCheckConstraint("ck_products_audit_order", "updated_at >= created_at");
        });
        builder.HasKey(product => product.Id).HasName("pk_products");
        builder.HasAlternateKey(product => product.Sku).HasName(PostgresProductCatalog.UniqueSkuConstraint);

        builder.Property(product => product.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(product => product.Sku).HasColumnName("sku").HasMaxLength(Product.MaxSkuLength);
        builder.Property(product => product.Name).HasColumnName("name").HasMaxLength(Product.MaxNameLength);
        builder.Property(product => product.Description).HasColumnName("description").HasMaxLength(Product.MaxDescriptionLength);
        // A declared numeric scale would round invalid input before the check constraint sees it.
        builder.Property(product => product.UnitPrice).HasColumnName("unit_price").HasColumnType("numeric");
        builder.Property(product => product.Currency).HasColumnName("currency").HasMaxLength(Product.UsdCurrency.Length);
        builder.Property(product => product.IsActive).HasColumnName("is_active");
        builder.Property(product => product.CreatedAtUtc).HasColumnName("created_at").HasColumnType("timestamp with time zone");
        builder.Property(product => product.UpdatedAtUtc).HasColumnName("updated_at").HasColumnType("timestamp with time zone");
        builder.Property<uint>("Version").HasColumnName("xmin").IsRowVersion();
    }
}
