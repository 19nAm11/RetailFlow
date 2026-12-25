using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PreserveOutboxTraceParent : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "trace_parent",
                schema: "retailflow",
                table: "outbox_events",
                type: "character varying(55)",
                maxLength: 55,
                nullable: true);

            migrationBuilder.Sql("""
                CREATE TRIGGER tr_outbox_trace_immutable
                BEFORE UPDATE ON retailflow.outbox_events FOR EACH ROW
                WHEN (NEW.trace_parent IS DISTINCT FROM OLD.trace_parent)
                EXECUTE FUNCTION retailflow.reject_outbox_envelope_update();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER tr_outbox_trace_immutable ON retailflow.outbox_events");
            migrationBuilder.DropColumn(
                name: "trace_parent",
                schema: "retailflow",
                table: "outbox_events");
        }
    }
}
