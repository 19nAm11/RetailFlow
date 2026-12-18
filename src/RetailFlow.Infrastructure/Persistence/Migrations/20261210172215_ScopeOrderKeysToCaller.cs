using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ScopeOrderKeysToCaller : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "is_legacy_store_binding",
                schema: "retailflow",
                table: "idempotency_records",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            // Keep the first completed binding as the caller's key and preserve all older store-specific replays.
            migrationBuilder.Sql("""
                ALTER TABLE retailflow.idempotency_records DISABLE TRIGGER tr_idempotency_records_complete_once;
                WITH ranked AS (
                    SELECT actor_user_id, store_id, operation, idempotency_key, row_number() OVER (
                        PARTITION BY actor_user_id, operation, idempotency_key ORDER BY completed_at, store_id
                    ) AS position
                    FROM retailflow.idempotency_records
                    WHERE operation = 'orders.create'
                )
                UPDATE retailflow.idempotency_records AS binding
                SET is_legacy_store_binding = true
                FROM ranked
                WHERE ranked.position > 1 AND
                    (binding.actor_user_id, binding.store_id, binding.operation, binding.idempotency_key) =
                    (ranked.actor_user_id, ranked.store_id, ranked.operation, ranked.idempotency_key);
                ALTER TABLE retailflow.idempotency_records ENABLE TRIGGER tr_idempotency_records_complete_once;

                CREATE FUNCTION retailflow.reject_new_legacy_store_binding() RETURNS trigger
                LANGUAGE plpgsql AS $legacy$
                BEGIN
                    RAISE EXCEPTION 'Legacy store bindings are reserved for historical records'
                        USING ERRCODE = '23514', CONSTRAINT = 'tr_idempotency_records_guard_legacy_binding';
                END;
                $legacy$;
                CREATE TRIGGER tr_idempotency_records_guard_legacy_binding
                BEFORE INSERT OR UPDATE ON retailflow.idempotency_records
                FOR EACH ROW WHEN (NEW.is_legacy_store_binding)
                EXECUTE FUNCTION retailflow.reject_new_legacy_store_binding();
                """);

            migrationBuilder.CreateIndex(
                name: "ux_idempotency_records_order_create_scope",
                schema: "retailflow",
                table: "idempotency_records",
                columns: new[] { "actor_user_id", "operation", "idempotency_key" },
                unique: true,
                filter: "operation = 'orders.create' AND NOT is_legacy_store_binding");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER tr_idempotency_records_guard_legacy_binding ON retailflow.idempotency_records;
                DROP FUNCTION retailflow.reject_new_legacy_store_binding();
                """);

            migrationBuilder.DropIndex(
                name: "ux_idempotency_records_order_create_scope",
                schema: "retailflow",
                table: "idempotency_records");

            migrationBuilder.DropColumn(
                name: "is_legacy_store_binding",
                schema: "retailflow",
                table: "idempotency_records");
        }
    }
}
