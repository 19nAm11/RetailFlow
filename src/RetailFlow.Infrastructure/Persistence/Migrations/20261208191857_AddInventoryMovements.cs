using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddInventoryMovements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "inventory_movements",
                schema: "retailflow",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    store_id = table.Column<Guid>(type: "uuid", nullable: false),
                    product_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    actor_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    worker_name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    correlation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    occurred_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    on_hand_before = table.Column<int>(type: "integer", nullable: false),
                    on_hand_after = table.Column<int>(type: "integer", nullable: false),
                    reserved_before = table.Column<int>(type: "integer", nullable: false),
                    reserved_after = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_inventory_movements", x => x.id);
                    table.CheckConstraint("ck_inventory_movements_actor", "(actor_user_id IS NULL) <> (worker_name IS NULL)\nAND (worker_name IS NULL OR (kind = 'release' AND worker_name ~ '[^[:space:]]'))");
                    table.CheckConstraint("ck_inventory_movements_correlation_id", "correlation_id <> '00000000-0000-0000-0000-000000000000'");
                    table.CheckConstraint("ck_inventory_movements_kind_deltas", "(kind = 'receipt' AND on_hand_after > on_hand_before AND reserved_after = reserved_before)\nOR (kind = 'correction' AND on_hand_after <> on_hand_before AND reserved_after = reserved_before)\nOR (kind = 'confirm' AND reserved_after < reserved_before\n    AND on_hand_before::bigint - on_hand_after = reserved_before::bigint - reserved_after)\nOR (kind = 'release' AND on_hand_after = on_hand_before AND reserved_after < reserved_before)");
                    table.CheckConstraint("ck_inventory_movements_quantities", "reserved_before >= 0 AND reserved_before <= on_hand_before\nAND reserved_after >= 0 AND reserved_after <= on_hand_after");
                    table.CheckConstraint("ck_inventory_movements_reason", "(reason IS NULL OR reason ~ '[^[:space:]]')\nAND (kind NOT IN ('receipt', 'correction') OR reason IS NOT NULL)");
                    table.ForeignKey(
                        name: "fk_inventory_movements_inventory",
                        columns: x => new { x.store_id, x.product_id },
                        principalSchema: "retailflow",
                        principalTable: "inventory",
                        principalColumns: new[] { "store_id", "product_id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_inventory_movements_users",
                        column: x => x.actor_user_id,
                        principalSchema: "retailflow",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_inventory_movements_actor_user_id",
                schema: "retailflow",
                table: "inventory_movements",
                column: "actor_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_inventory_movements_balance_history",
                schema: "retailflow",
                table: "inventory_movements",
                columns: new[] { "store_id", "product_id", "occurred_at", "id" },
                descending: new[] { false, false, true, true });

            migrationBuilder.CreateIndex(
                name: "ix_inventory_movements_correlation_id",
                schema: "retailflow",
                table: "inventory_movements",
                column: "correlation_id");

            migrationBuilder.Sql("""
                CREATE FUNCTION retailflow.reject_inventory_movement_mutation() RETURNS trigger
                LANGUAGE plpgsql AS $append_only$
                BEGIN
                    RAISE EXCEPTION 'Inventory movements are append-only' USING ERRCODE = '23514';
                END;
                $append_only$;

                CREATE TRIGGER tr_inventory_movements_append_only
                BEFORE UPDATE OR DELETE OR TRUNCATE ON retailflow.inventory_movements
                FOR EACH STATEMENT EXECUTE FUNCTION retailflow.reject_inventory_movement_mutation();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "inventory_movements",
                schema: "retailflow");

            migrationBuilder.Sql("DROP FUNCTION retailflow.reject_inventory_movement_mutation();");
        }
    }
}
