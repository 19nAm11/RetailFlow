using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddOrderAnalyticsProjection : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "order_analytics",
                schema: "retailflow",
                columns: table => new
                {
                    order_id = table.Column<Guid>(type: "uuid", nullable: false),
                    store_id = table.Column<Guid>(type: "uuid", nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    state_changed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    completed_sales_amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    last_event_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_order_analytics", x => new { x.order_id, x.store_id });
                    table.CheckConstraint("ck_order_analytics_sales", "completed_sales_amount >= 0 AND (status = 'confirmed' OR completed_sales_amount = 0)");
                    table.CheckConstraint("ck_order_analytics_status", "status IN ('reserved', 'confirmed', 'cancelled', 'expired')");
                    table.CheckConstraint("ck_order_analytics_times", "state_changed_at >= created_at");
                    table.ForeignKey(
                        name: "fk_order_analytics_orders",
                        columns: x => new { x.order_id, x.store_id },
                        principalSchema: "retailflow",
                        principalTable: "orders",
                        principalColumns: new[] { "id", "store_id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_order_analytics_store_confirmed",
                schema: "retailflow",
                table: "order_analytics",
                columns: new[] { "store_id", "state_changed_at" },
                filter: "status = 'confirmed'");

            migrationBuilder.CreateIndex(
                name: "ix_order_analytics_store_created",
                schema: "retailflow",
                table: "order_analytics",
                columns: new[] { "store_id", "created_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "order_analytics",
                schema: "retailflow");
        }
    }
}
