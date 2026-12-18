using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RetailFlow.Application.Access;
using RetailFlow.Infrastructure.Persistence.Entities;

namespace RetailFlow.Infrastructure.Persistence.Configurations;

internal sealed class StoreMembershipConfiguration : IEntityTypeConfiguration<StoreMembership>
{
    public void Configure(EntityTypeBuilder<StoreMembership> builder)
    {
        builder.ToTable("store_memberships", table =>
        {
            table.HasCheckConstraint("ck_store_memberships_role", $"role IN ('{StoreRoles.Viewer}', '{StoreRoles.Associate}', '{StoreRoles.Manager}')");
            table.HasCheckConstraint("ck_store_memberships_revoked_at", "revoked_at IS NULL OR revoked_at >= granted_at");
        });
        builder.HasKey(membership => new { membership.UserId, membership.StoreId }).HasName("pk_store_memberships");

        builder.Property(membership => membership.UserId).HasColumnName("user_id");
        builder.Property(membership => membership.StoreId).HasColumnName("store_id");
        builder.Property(membership => membership.Role).HasColumnName("role").HasMaxLength(16).UseCollation("C");
        builder.Property(membership => membership.GrantedAt).HasColumnName("granted_at").HasColumnType("timestamp with time zone");
        builder.Property(membership => membership.RevokedAt).HasColumnName("revoked_at").HasColumnType("timestamp with time zone");

        builder.HasOne(membership => membership.User).WithMany().HasForeignKey(membership => membership.UserId)
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_store_memberships_users");
        builder.HasOne(membership => membership.Store).WithMany().HasForeignKey(membership => membership.StoreId)
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_store_memberships_stores");

        builder.HasIndex(membership => membership.StoreId).HasDatabaseName("ix_store_memberships_store_id");
        builder.HasIndex(membership => new { membership.StoreId, membership.UserId })
            .HasFilter("revoked_at IS NULL").HasDatabaseName("ix_store_memberships_active_by_store");
    }
}
