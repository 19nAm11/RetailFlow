using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Orders;
using RetailFlow.Infrastructure.Persistence.Entities;

namespace RetailFlow.Infrastructure.Persistence.Configurations;

internal sealed class OrderEventConfiguration : IEntityTypeConfiguration<OrderEvent>
{
    public void Configure(EntityTypeBuilder<OrderEvent> builder)
    {
        builder.ToTable("order_events", table =>
        {
            table.HasTrigger("tr_order_events_append_only");
            table.HasTrigger("tr_order_events_validate_transition");
            table.HasCheckConstraint("ck_order_events_sequence", $$"""
                (sequence = 1 AND event_type = '{{OrderReserved.EventType}}')
                OR (sequence = 2 AND event_type IN ('{{OrderConfirmed.EventType}}', '{{OrderCancelled.EventType}}', '{{OrderExpired.EventType}}'))
                """);
            table.HasCheckConstraint("ck_order_events_actor", $$"""
                (event_type = '{{OrderExpired.EventType}}' AND actor_user_id IS NULL AND process_name IS NOT NULL AND btrim(process_name) <> '')
                OR (event_type <> '{{OrderExpired.EventType}}' AND actor_user_id IS NOT NULL AND process_name IS NULL)
                """);
            table.HasCheckConstraint("ck_order_events_correlation", "correlation_id <> '00000000-0000-0000-0000-000000000000'");
        });
        builder.HasKey(row => new { row.OrderId, row.Sequence }).HasName("pk_order_events");
        builder.Property(row => row.OrderId).HasColumnName("order_id");
        builder.Property(row => row.Sequence).HasColumnName("sequence").ValueGeneratedNever();
        builder.Property(row => row.EventType).HasColumnName("event_type").HasMaxLength(64);
        builder.Property(row => row.OccurredAtUtc).HasColumnName("occurred_at").HasColumnType("timestamp with time zone");
        builder.Property(row => row.ActorUserId).HasColumnName("actor_user_id");
        builder.Property(row => row.ProcessName).HasColumnName("process_name").HasMaxLength(100);
        builder.Property(row => row.CorrelationId).HasColumnName("correlation_id");
        builder.HasOne<Order>().WithMany().HasForeignKey(row => row.OrderId)
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_order_events_orders");
        builder.HasOne<UserAccount>().WithMany().HasForeignKey(row => row.ActorUserId)
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_order_events_users");
        builder.HasIndex(row => row.ActorUserId).HasDatabaseName("ix_order_events_actor");
    }
}
