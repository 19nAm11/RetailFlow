using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddInventoryBalances : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "inventory",
                schema: "retailflow",
                columns: table => new
                {
                    store_id = table.Column<Guid>(type: "uuid", nullable: false),
                    product_id = table.Column<Guid>(type: "uuid", nullable: false),
                    on_hand = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    reserved = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    reorder_threshold = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_inventory", x => new { x.store_id, x.product_id });
                    table.CheckConstraint("ck_inventory_on_hand_nonnegative", "on_hand >= 0");
                    table.CheckConstraint("ck_inventory_reorder_threshold_nonnegative", "reorder_threshold >= 0");
                    table.CheckConstraint("ck_inventory_reserved_nonnegative", "reserved >= 0");
                    table.CheckConstraint("ck_inventory_reserved_within_on_hand", "reserved <= on_hand");
                    table.ForeignKey(
                        name: "fk_inventory_products",
                        column: x => x.product_id,
                        principalSchema: "retailflow",
                        principalTable: "products",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_inventory_stores",
                        column: x => x.store_id,
                        principalSchema: "retailflow",
                        principalTable: "stores",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_inventory_product_id",
                schema: "retailflow",
                table: "inventory",
                column: "product_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "inventory",
                schema: "retailflow");
        }
    }
}
