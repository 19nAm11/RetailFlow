using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RetailFlow.Domain.Inventory;
using RetailFlow.Infrastructure.Persistence.Entities;

namespace RetailFlow.Infrastructure.Persistence.Configurations;

internal sealed class InventoryMovementConfiguration : IEntityTypeConfiguration<InventoryMovement>
{
    public void Configure(EntityTypeBuilder<InventoryMovement> builder)
    {
        builder.ToTable("inventory_movements", table =>
        {
            table.HasTrigger("tr_inventory_movements_append_only");
            table.HasTrigger("tr_inventory_movements_check_links");
            table.HasTrigger("tr_inventory_movements_require_active_store_on_adjustment");
            table.HasTrigger("tr_inventory_movements_require_active_product_on_reserve");
            table.HasCheckConstraint("ck_inventory_movements_id", "id <> '00000000-0000-0000-0000-000000000000'");
            table.HasCheckConstraint("ck_inventory_movements_correlation_id", "correlation_id <> '00000000-0000-0000-0000-000000000000'");
            table.HasCheckConstraint("ck_inventory_movements_links", """
                (event_id IS NULL AND order_id IS NULL AND kind <> 'reserve')
                OR (event_id IS NOT NULL AND ((kind IN ('receipt', 'correction') AND order_id IS NULL)
                    OR (kind IN ('reserve', 'confirm', 'release') AND order_id IS NOT NULL)))
                """);
            table.HasCheckConstraint("ck_inventory_movements_quantities", """
                reserved_before >= 0 AND reserved_before <= on_hand_before
                AND reserved_after >= 0 AND reserved_after <= on_hand_after
                """);
            table.HasCheckConstraint("ck_inventory_movements_actor", """
                (actor_user_id IS NULL) <> (worker_name IS NULL)
                AND (worker_name IS NULL OR (kind = 'release' AND worker_name ~ '[^[:space:]]'))
                """);
            table.HasCheckConstraint("ck_inventory_movements_reason", """
                (reason IS NULL OR reason ~ '[^[:space:]]')
                AND (kind NOT IN ('receipt', 'correction') OR reason IS NOT NULL)
                """);
            table.HasCheckConstraint("ck_inventory_movements_kind_deltas", """
                (kind = 'receipt' AND on_hand_after > on_hand_before AND reserved_after = reserved_before)
                OR (kind = 'correction' AND on_hand_after <> on_hand_before AND reserved_after = reserved_before)
                OR (kind = 'confirm' AND reserved_after < reserved_before
                    AND on_hand_before::bigint - on_hand_after = reserved_before::bigint - reserved_after)
                OR (kind = 'release' AND on_hand_after = on_hand_before AND reserved_after < reserved_before)
                OR (kind = 'reserve' AND on_hand_after = on_hand_before AND reserved_after > reserved_before)
                """);
        });

        builder.HasKey(movement => movement.Id).HasName("pk_inventory_movements");
        builder.Property(movement => movement.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(movement => movement.StoreId).HasColumnName("store_id");
        builder.Property(movement => movement.ProductId).HasColumnName("product_id");
        builder.Property(movement => movement.Kind).HasColumnName("kind").HasMaxLength(16)
            .HasConversion(kind => kind.ToString().ToLowerInvariant(), kind => Enum.Parse<InventoryMovementKind>(kind, true));
        builder.Property(movement => movement.Reason).HasColumnName("reason").HasMaxLength(InventoryMovement.MaxReasonLength);
        builder.Property(movement => movement.ActorUserId).HasColumnName("actor_user_id");
        builder.Property(movement => movement.WorkerName).HasColumnName("worker_name").HasMaxLength(InventoryMovement.MaxWorkerNameLength);
        builder.Property(movement => movement.CorrelationId).HasColumnName("correlation_id");
        builder.Property(movement => movement.OrderId).HasColumnName("order_id");
        builder.Property(movement => movement.EventId).HasColumnName("event_id");
        builder.Property(movement => movement.OccurredAtUtc).HasColumnName("occurred_at").HasColumnType("timestamp with time zone");
        builder.Property(movement => movement.OnHandBefore).HasColumnName("on_hand_before");
        builder.Property(movement => movement.OnHandAfter).HasColumnName("on_hand_after");
        builder.Property(movement => movement.ReservedBefore).HasColumnName("reserved_before");
        builder.Property(movement => movement.ReservedAfter).HasColumnName("reserved_after");
        builder.Ignore(movement => movement.OnHandDelta);
        builder.Ignore(movement => movement.ReservedDelta);

        builder.HasOne<InventoryBalance>().WithMany("_movements")
            .HasForeignKey(movement => new { movement.StoreId, movement.ProductId })
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_inventory_movements_inventory");
        builder.HasOne<UserAccount>().WithMany().HasForeignKey(movement => movement.ActorUserId)
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_inventory_movements_users");
        builder.HasOne<OutboxEvent>().WithMany().HasPrincipalKey(message => new { message.EventId, message.StoreId })
            .HasForeignKey(movement => new { movement.EventId, movement.StoreId })
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_inventory_movements_outbox_event");

        builder.HasIndex(movement => movement.ActorUserId).HasDatabaseName("ix_inventory_movements_actor_user_id");
        builder.HasIndex(movement => new { movement.StoreId, movement.ProductId, movement.OccurredAtUtc, movement.Id })
            .IsDescending(false, false, true, true).HasDatabaseName("ix_inventory_movements_balance_history");
        builder.HasIndex(movement => new { movement.StoreId, movement.OccurredAtUtc, movement.Id })
            .IsDescending(false, true, true).HasDatabaseName("ix_inventory_movements_store_history");
        builder.HasIndex(movement => new { movement.EventId, movement.StoreId })
            .HasFilter("event_id IS NOT NULL").HasDatabaseName("ix_inventory_movements_event");
        builder.HasIndex(movement => new { movement.OrderId, movement.StoreId, movement.ProductId })
            .HasFilter("order_id IS NOT NULL").HasDatabaseName("ix_inventory_movements_order_item");
        builder.HasIndex(movement => new { movement.OrderId, movement.ProductId }, "ux_inventory_movements_reserve")
            .IsUnique().HasFilter("order_id IS NOT NULL AND kind = 'reserve'");
        builder.HasIndex(movement => new { movement.OrderId, movement.ProductId }, "ux_inventory_movements_terminal")
            .IsUnique().HasFilter("order_id IS NOT NULL AND kind IN ('confirm', 'release')");
        builder.HasIndex(movement => movement.CorrelationId).HasDatabaseName("ix_inventory_movements_correlation_id");
    }
}
