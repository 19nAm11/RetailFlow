using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RetailFlow.Application.Orders;
using RetailFlow.Domain.Orders;
using RetailFlow.Domain.Stores;
using RetailFlow.Infrastructure.Persistence.Entities;

namespace RetailFlow.Infrastructure.Persistence.Configurations;

internal sealed class IdempotencyRecordConfiguration : IEntityTypeConfiguration<IdempotencyRecord>
{
    public void Configure(EntityTypeBuilder<IdempotencyRecord> builder)
    {
        builder.ToTable("idempotency_records", table =>
        {
            table.HasTrigger("tr_idempotency_records_complete_once");
            table.HasTrigger("tr_idempotency_records_complete_on_commit");
            table.HasTrigger("tr_idempotency_records_retain_order_bindings");
            table.HasTrigger("tr_idempotency_records_protect_truncate");
            table.HasTrigger("tr_idempotency_records_guard_legacy_binding");
            table.HasCheckConstraint("ck_idempotency_records_key", "idempotency_key ~ '^[A-Za-z0-9._-]+$'");
            table.HasCheckConstraint("ck_idempotency_records_operation", "operation ~ '^[a-z][a-z0-9._-]*$'");
            table.HasCheckConstraint("ck_idempotency_records_hash", "octet_length(request_hash) = 32");
            table.HasCheckConstraint("ck_idempotency_records_body", "response_body IS NULL OR (octet_length(response_body) <= 65536 AND response_body IS JSON)");
            table.HasCheckConstraint("ck_idempotency_records_lifecycle", $$"""
                (status = 'processing' AND completed_at IS NULL AND response_status IS NULL AND response_body IS NULL AND order_id IS NULL)
                OR (status = 'completed' AND completed_at IS NOT NULL AND completed_at >= created_at
                    AND response_status IS NOT NULL AND response_status BETWEEN 200 AND 299
                    AND (response_status NOT IN (204, 205) OR response_body IS NULL)
                    AND ((operation = '{{OrderCreationRequestHash.Operation}}' AND order_id IS NOT NULL AND response_status = 201 AND response_body IS NULL)
                        OR (operation <> '{{OrderCreationRequestHash.Operation}}' AND order_id IS NULL)))
                """);
        });

        builder.HasKey(record => new { record.ActorUserId, record.StoreId, record.Operation, record.IdempotencyKey })
            .HasName("pk_idempotency_records");
        builder.Property(record => record.ActorUserId).HasColumnName("actor_user_id");
        builder.Property(record => record.StoreId).HasColumnName("store_id");
        builder.Property(record => record.Operation).HasColumnName("operation").HasMaxLength(IdempotencyScope.MaxOperationLength).UseCollation("C");
        builder.Property(record => record.IdempotencyKey).HasColumnName("idempotency_key").HasMaxLength(IdempotencyScope.MaxKeyLength).UseCollation("C");
        builder.Property(record => record.IsLegacyStoreBinding).HasColumnName("is_legacy_store_binding").HasDefaultValue(false);
        builder.Property(record => record.RequestHash).HasColumnName("request_hash").HasColumnType("bytea");
        builder.Property(record => record.Status).HasColumnName("status").HasMaxLength(16);
        builder.Property(record => record.ResponseStatus).HasColumnName("response_status");
        builder.Property(record => record.ResponseBody).HasColumnName("response_body");
        builder.Property(record => record.OrderId).HasColumnName("order_id");
        builder.Property(record => record.CreatedAtUtc).HasColumnName("created_at").HasColumnType("timestamp with time zone")
            .HasDefaultValueSql("statement_timestamp()");
        builder.Property(record => record.CompletedAtUtc).HasColumnName("completed_at").HasColumnType("timestamp with time zone");

        builder.HasOne<UserAccount>().WithMany().HasForeignKey(record => record.ActorUserId)
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_idempotency_records_users");
        builder.HasOne<Store>().WithMany().HasForeignKey(record => record.StoreId)
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_idempotency_records_stores");
        builder.HasOne<Order>().WithOne().HasPrincipalKey<Order>(order => new { order.Id, order.StoreId, order.CreatedByUserId })
            .HasForeignKey<IdempotencyRecord>(record => new { record.OrderId, record.StoreId, record.ActorUserId })
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("fk_idempotency_records_orders");

        builder.HasIndex(record => record.StoreId).HasDatabaseName("ix_idempotency_records_store");
        builder.HasIndex(record => new { record.ActorUserId, record.Operation, record.IdempotencyKey }).IsUnique()
            .HasDatabaseName("ux_idempotency_records_order_create_scope")
            .HasFilter($"operation = '{OrderCreationRequestHash.Operation}' AND NOT is_legacy_store_binding");
        builder.HasIndex(record => new { record.OrderId, record.StoreId, record.ActorUserId }).IsUnique()
            .HasDatabaseName("ux_idempotency_records_order");
    }
}
