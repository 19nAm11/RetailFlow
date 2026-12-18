using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Persistence.Entities;

namespace RetailFlow.Infrastructure.Persistence.Configurations;

internal sealed class AccessAuditConfiguration : IEntityTypeConfiguration<AccessAuditEntry>
{
    public void Configure(EntityTypeBuilder<AccessAuditEntry> builder)
    {
        builder.ToTable("access_audit", table =>
        {
            table.HasTrigger("tr_access_audit_append_only");
            table.HasCheckConstraint("ck_access_audit_id", "id <> '00000000-0000-0000-0000-000000000000'");
            table.HasCheckConstraint("ck_access_audit_action_outcome", "action ~ '[^[:space:]]' AND outcome ~ '[^[:space:]]'");
            table.HasCheckConstraint("ck_access_audit_details", "jsonb_typeof(details) = 'object'");
            table.HasCheckConstraint("ck_access_audit_membership_store", "action NOT LIKE 'membership.%' OR store_id IS NOT NULL");
        });
        builder.HasKey(entry => entry.Id).HasName("pk_access_audit");

        builder.Property(entry => entry.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(entry => entry.ActorUserId).HasColumnName("actor_user_id");
        builder.Property(entry => entry.TargetUserId).HasColumnName("target_user_id");
        builder.Property(entry => entry.StoreId).HasColumnName("store_id");
        builder.Property(entry => entry.Action).HasColumnName("action").HasMaxLength(32);
        builder.Property(entry => entry.Outcome).HasColumnName("outcome").HasMaxLength(16);
        builder.Property(entry => entry.Details).HasColumnName("details").HasColumnType("jsonb");
        builder.Property(entry => entry.OccurredAt).HasColumnName("occurred_at").HasColumnType("timestamp with time zone");

        builder.HasOne<UserAccount>().WithMany().HasForeignKey(entry => entry.ActorUserId)
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_access_audit_actor_user");
        builder.HasOne<UserAccount>().WithMany().HasForeignKey(entry => entry.TargetUserId)
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_access_audit_target_user");
        builder.HasOne<Store>().WithMany().HasForeignKey(entry => entry.StoreId)
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_access_audit_store");

        builder.HasIndex(entry => entry.ActorUserId).HasDatabaseName("ix_access_audit_actor_user_id");
        builder.HasIndex(entry => entry.StoreId).HasDatabaseName("ix_access_audit_store_id");
        builder.HasIndex(entry => new { entry.TargetUserId, entry.OccurredAt, entry.Id })
            .IsDescending(false, true, true).HasDatabaseName("ix_access_audit_target_history");
    }
}
