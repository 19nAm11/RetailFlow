using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RetailFlow.Infrastructure.Persistence.Entities;

namespace RetailFlow.Infrastructure.Persistence.Configurations;

internal sealed class ProcessedMessageConfiguration : IEntityTypeConfiguration<ProcessedMessage>
{
    public void Configure(EntityTypeBuilder<ProcessedMessage> builder)
    {
        builder.ToTable("processed_messages", table =>
        {
            table.HasCheckConstraint("ck_processed_messages_event_id", "event_id <> '00000000-0000-0000-0000-000000000000'");
            table.HasCheckConstraint("ck_processed_messages_version", "schema_version > 0");
            table.HasCheckConstraint("ck_processed_messages_consumer_name",
                "consumer_name ~ '[^[:space:]]' AND consumer_name !~ '^[[:space:]]|[[:space:]]$'");
            table.HasCheckConstraint("ck_processed_messages_event_type", "event_type ~ '[^[:space:]]'");
            table.HasCheckConstraint("ck_processed_messages_result_code", "result_code ~ '[^[:space:]]'");
        });

        builder.HasKey(message => new { message.ConsumerName, message.EventId }).HasName("pk_processed_messages");
        builder.Property(message => message.ConsumerName).HasColumnName("consumer_name").HasMaxLength(64).UseCollation("C");
        builder.Property(message => message.EventId).HasColumnName("event_id");
        builder.Property(message => message.EventType).HasColumnName("event_type").HasMaxLength(64);
        builder.Property(message => message.SchemaVersion).HasColumnName("schema_version");
        builder.Property(message => message.ProcessedAtUtc).HasColumnName("processed_at").HasColumnType("timestamp with time zone");
        builder.Property(message => message.ResultCode).HasColumnName("result_code").HasMaxLength(32);
    }
}
