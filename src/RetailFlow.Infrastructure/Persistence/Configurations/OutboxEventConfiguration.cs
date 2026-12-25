using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Orders;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Persistence.Entities;

namespace RetailFlow.Infrastructure.Persistence.Configurations;

internal sealed class OutboxEventConfiguration : IEntityTypeConfiguration<OutboxEvent>
{
    public void Configure(EntityTypeBuilder<OutboxEvent> builder)
    {
        builder.ToTable("outbox_events", table =>
        {
            table.HasTrigger("tr_outbox_events_preserve_envelope");
            table.HasTrigger("tr_outbox_events_retain_unpublished");
            table.HasTrigger("tr_outbox_events_protect_truncate");
            table.HasCheckConstraint("ck_outbox_events_event_id", "event_id <> '00000000-0000-0000-0000-000000000000'");
            table.HasCheckConstraint("ck_outbox_events_scope", $$"""
                aggregate_id <> '00000000-0000-0000-0000-000000000000'
                AND ((event_type = 'inventory.adjusted' AND order_id IS NULL AND aggregate_id = store_id)
                    OR (event_type IN ('order.created', '{{OrderReserved.EventType}}', 'order.confirmed', 'order.cancelled', 'order.expired')
                        AND order_id IS NOT NULL AND aggregate_id = order_id))
                """);
            table.HasCheckConstraint("ck_outbox_events_version", "schema_version > 0");
            table.HasCheckConstraint("ck_outbox_events_payload_object", "jsonb_typeof(payload) = 'object'");
            table.HasCheckConstraint("ck_outbox_events_attempts", "attempt_count >= 0");
            table.HasCheckConstraint("ck_outbox_events_dispatch_time", "dispatch_after_at >= occurred_at");
            table.HasCheckConstraint("ck_outbox_events_claim", """
                (claim_token IS NULL AND claimed_at IS NULL)
                OR (claim_token IS NOT NULL AND claim_token <> '00000000-0000-0000-0000-000000000000'
                    AND claimed_at IS NOT NULL AND claimed_at >= occurred_at AND dispatch_after_at > claimed_at
                    AND attempt_count > 0 AND published_at IS NULL AND quarantined_at IS NULL)
                """);
            table.HasCheckConstraint("ck_outbox_events_publication", """
                published_at IS NULL OR (published_at >= occurred_at AND quarantined_at IS NULL
                    AND claim_token IS NULL AND attempt_count > 0)
                """);
            table.HasCheckConstraint("ck_outbox_events_quarantine", """
                quarantined_at IS NULL OR (quarantined_at >= occurred_at AND published_at IS NULL
                    AND claim_token IS NULL AND attempt_count > 0 AND last_error_code IS NOT NULL)
                """);
            table.HasCheckConstraint("ck_outbox_events_error_code", "last_error_code IS NULL OR last_error_code ~ '^[A-Za-z0-9][A-Za-z0-9_.-]*$'");
        });

        builder.HasKey(message => message.EventId).HasName("pk_outbox_events");
        builder.HasAlternateKey(message => new { message.EventId, message.StoreId }).HasName("uq_outbox_events_store");
        builder.Property(message => message.EventId).HasColumnName("event_id").ValueGeneratedNever();
        builder.Property(message => message.AggregateId).HasColumnName("aggregate_id");
        builder.Property(message => message.StoreId).HasColumnName("store_id");
        builder.Property(message => message.OrderId).HasColumnName("order_id");
        builder.Property(message => message.EventType).HasColumnName("event_type").HasMaxLength(64);
        builder.Property(message => message.SchemaVersion).HasColumnName("schema_version");
        builder.Property(message => message.TraceParent).HasColumnName("trace_parent").HasMaxLength(55);
        builder.Property(message => message.Payload).HasColumnName("payload").HasColumnType("jsonb");
        builder.Property(message => message.CreatedAtUtc).HasColumnName("occurred_at").HasColumnType("timestamp with time zone");
        builder.Property(message => message.DispatchAfterAtUtc).HasColumnName("dispatch_after_at").HasColumnType("timestamp with time zone");
        builder.Property(message => message.AttemptCount).HasColumnName("attempt_count").HasDefaultValue(0);
        builder.Property(message => message.ClaimToken).HasColumnName("claim_token");
        builder.Property(message => message.ClaimedAtUtc).HasColumnName("claimed_at").HasColumnType("timestamp with time zone");
        builder.Property(message => message.PublishedAtUtc).HasColumnName("published_at").HasColumnType("timestamp with time zone");
        builder.Property(message => message.QuarantinedAtUtc).HasColumnName("quarantined_at").HasColumnType("timestamp with time zone");
        builder.Property(message => message.LastErrorCode).HasColumnName("last_error_code").HasMaxLength(64);

        builder.HasOne<Store>().WithMany().HasForeignKey(message => message.StoreId)
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_outbox_events_stores");
        builder.HasOne<Order>().WithMany().HasPrincipalKey(order => new { order.Id, order.StoreId })
            .HasForeignKey(message => new { message.OrderId, message.StoreId })
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_outbox_events_orders");

        builder.HasIndex(message => message.StoreId).HasDatabaseName("ix_outbox_events_store_id");
        builder.HasIndex(message => new { message.OrderId, message.StoreId }).HasDatabaseName("ix_outbox_events_order_store");
        builder.HasIndex(message => new { message.DispatchAfterAtUtc, message.EventId })
            .HasDatabaseName("ix_outbox_events_dispatch").HasFilter("published_at IS NULL AND quarantined_at IS NULL");
        builder.HasIndex(message => message.OrderId, "ux_outbox_events_order_created")
            .IsUnique().HasFilter($"event_type IN ('order.created', '{OrderReserved.EventType}')");
        builder.HasIndex(message => message.OrderId, "ux_outbox_events_order_terminal")
            .IsUnique().HasFilter("event_type IN ('order.confirmed', 'order.cancelled', 'order.expired')");
    }
}
