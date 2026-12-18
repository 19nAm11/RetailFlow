using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RetailFlow.Domain.Stores;

namespace RetailFlow.Infrastructure.Persistence.Configurations;

internal sealed class StoreConfiguration : IEntityTypeConfiguration<Store>
{
    public void Configure(EntityTypeBuilder<Store> builder)
    {
        builder.ToTable("stores", table =>
        {
            table.HasCheckConstraint("ck_stores_id_nonempty", "id <> '00000000-0000-0000-0000-000000000000'");
            table.HasCheckConstraint("ck_stores_code_canonical", "code ~ '^[A-Z0-9][A-Z0-9_-]*$'");
            table.HasCheckConstraint("ck_stores_name_nonblank", "name ~ '[^[:space:]]'");
            table.HasCheckConstraint("ck_stores_city_nonblank", "city ~ '[^[:space:]]'");
            table.HasCheckConstraint("ck_stores_region_nonblank", "region IS NULL OR region ~ '[^[:space:]]'");
            table.HasCheckConstraint("ck_stores_country_code", "country_code COLLATE \"C\" ~ '^[A-Z]{2}$'");
            table.HasCheckConstraint("ck_stores_audit_order", "updated_at >= created_at");
        });
        builder.HasKey(store => store.Id).HasName("pk_stores");
        builder.HasAlternateKey(store => store.Code).HasName("uq_stores_code");

        builder.Property(store => store.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(store => store.Code).HasColumnName("code").HasMaxLength(Store.MaxCodeLength).UseCollation("C");
        builder.Property(store => store.Name).HasColumnName("name").HasMaxLength(Store.MaxNameLength);
        builder.Property(store => store.City).HasColumnName("city").HasMaxLength(Store.MaxLocationFieldLength);
        builder.Property(store => store.Region).HasColumnName("region").HasMaxLength(Store.MaxLocationFieldLength);
        builder.Property(store => store.CountryCode).HasColumnName("country_code").HasMaxLength(Store.CountryCodeLength);
        builder.Property(store => store.IsActive).HasColumnName("is_active");
        builder.Property(store => store.CreatedAtUtc).HasColumnName("created_at").HasColumnType("timestamp with time zone");
        builder.Property(store => store.UpdatedAtUtc).HasColumnName("updated_at").HasColumnType("timestamp with time zone");
        builder.Property<uint>("Version").HasColumnName("xmin").IsRowVersion();
    }
}
