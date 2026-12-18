using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RetailFlow.Infrastructure.Persistence.Entities;

namespace RetailFlow.Infrastructure.Persistence.Configurations;

internal sealed class AnalyticsRebuildRunConfiguration : IEntityTypeConfiguration<AnalyticsRebuildRun>
{
    public void Configure(EntityTypeBuilder<AnalyticsRebuildRun> builder)
    {
        builder.ToTable("analytics_rebuild_runs", table =>
        {
            table.HasTrigger("tr_analytics_rebuild_runs_append_only");
            table.HasCheckConstraint("ck_analytics_rebuild_runs_time", "completed_at >= snapshot_at");
        });
        builder.HasKey(row => row.RunId).HasName("pk_analytics_rebuild_runs");
        builder.Property(row => row.RunId).HasColumnName("run_id").ValueGeneratedNever();
        builder.Property(row => row.SnapshotAtUtc).HasColumnName("snapshot_at");
        builder.Property(row => row.CompletedAtUtc).HasColumnName("completed_at");
        builder.Property(row => row.OperatorName).HasColumnName("operator_name").HasMaxLength(128);
        builder.Property(row => row.Ticket).HasColumnName("ticket").HasMaxLength(80);
        builder.Property(row => row.Report).HasColumnName("report").HasColumnType("jsonb");
    }
}
