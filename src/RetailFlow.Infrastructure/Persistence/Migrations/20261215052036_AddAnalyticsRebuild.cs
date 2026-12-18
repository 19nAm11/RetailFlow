using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddAnalyticsRebuild : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<Guid>(
                name: "last_event_id",
                schema: "retailflow",
                table: "order_analytics",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.CreateTable(
                name: "analytics_rebuild_runs",
                schema: "retailflow",
                columns: table => new
                {
                    run_id = table.Column<Guid>(type: "uuid", nullable: false),
                    snapshot_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    completed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    operator_name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ticket = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    report = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_analytics_rebuild_runs", x => x.run_id);
                    table.CheckConstraint("ck_analytics_rebuild_runs_time", "completed_at >= snapshot_at");
                });

            migrationBuilder.Sql("""
                CREATE TRIGGER tr_analytics_rebuild_runs_append_only BEFORE UPDATE OR DELETE OR TRUNCATE ON retailflow.analytics_rebuild_runs
                    FOR EACH STATEMENT EXECUTE FUNCTION retailflow.reject_retained_history_change();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "analytics_rebuild_runs",
                schema: "retailflow");

            migrationBuilder.AlterColumn<Guid>(
                name: "last_event_id",
                schema: "retailflow",
                table: "order_analytics",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);
        }
    }
}
