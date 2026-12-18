using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPersistentIdempotency : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddUniqueConstraint(
                name: "uq_orders_store_creator",
                schema: "retailflow",
                table: "orders",
                columns: new[] { "id", "store_id", "created_by_user_id" });

            migrationBuilder.CreateTable(
                name: "idempotency_records",
                schema: "retailflow",
                columns: table => new
                {
                    actor_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    store_id = table.Column<Guid>(type: "uuid", nullable: false),
                    operation = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C"),
                    idempotency_key = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false, collation: "C"),
                    request_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    response_status = table.Column<int>(type: "integer", nullable: true),
                    response_body = table.Column<string>(type: "text", nullable: true),
                    order_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "statement_timestamp()"),
                    completed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_idempotency_records", x => new { x.actor_user_id, x.store_id, x.operation, x.idempotency_key });
                    table.CheckConstraint("ck_idempotency_records_body", "response_body IS NULL OR (octet_length(response_body) <= 65536 AND response_body IS JSON)");
                    table.CheckConstraint("ck_idempotency_records_hash", "octet_length(request_hash) = 32");
                    table.CheckConstraint("ck_idempotency_records_key", "idempotency_key ~ '^[A-Za-z0-9._-]+$'");
                    table.CheckConstraint("ck_idempotency_records_lifecycle", "(status = 'processing' AND completed_at IS NULL AND response_status IS NULL AND response_body IS NULL AND order_id IS NULL)\nOR (status = 'completed' AND completed_at IS NOT NULL AND completed_at >= created_at\n    AND response_status IS NOT NULL AND response_status BETWEEN 200 AND 299\n    AND (response_status NOT IN (204, 205) OR response_body IS NULL)\n    AND ((operation = 'orders.create' AND order_id IS NOT NULL AND response_status = 201 AND response_body IS NULL)\n        OR (operation <> 'orders.create' AND order_id IS NULL)))");
                    table.CheckConstraint("ck_idempotency_records_operation", "operation ~ '^[a-z][a-z0-9._-]*$'");
                    table.ForeignKey(
                        name: "fk_idempotency_records_orders",
                        columns: x => new { x.order_id, x.store_id, x.actor_user_id },
                        principalSchema: "retailflow",
                        principalTable: "orders",
                        principalColumns: new[] { "id", "store_id", "created_by_user_id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_idempotency_records_stores",
                        column: x => x.store_id,
                        principalSchema: "retailflow",
                        principalTable: "stores",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_idempotency_records_users",
                        column: x => x.actor_user_id,
                        principalSchema: "retailflow",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_idempotency_records_store",
                schema: "retailflow",
                table: "idempotency_records",
                column: "store_id");

            migrationBuilder.CreateIndex(
                name: "ux_idempotency_records_order",
                schema: "retailflow",
                table: "idempotency_records",
                columns: new[] { "order_id", "store_id", "actor_user_id" },
                unique: true);

            migrationBuilder.Sql("""
                CREATE FUNCTION retailflow.guard_idempotency_completion() RETURNS trigger
                LANGUAGE plpgsql AS $complete_once$
                BEGIN
                    IF OLD.status <> 'processing' OR NEW.status <> 'completed'
                        OR (NEW.actor_user_id, NEW.store_id, NEW.operation, NEW.idempotency_key, NEW.request_hash, NEW.created_at)
                            IS DISTINCT FROM
                           (OLD.actor_user_id, OLD.store_id, OLD.operation, OLD.idempotency_key, OLD.request_hash, OLD.created_at) THEN
                        RAISE EXCEPTION 'An idempotency claim can only be completed once' USING ERRCODE = '23514';
                    END IF;
                    RETURN NEW;
                END;
                $complete_once$;

                CREATE TRIGGER tr_idempotency_records_complete_once BEFORE UPDATE ON retailflow.idempotency_records
                FOR EACH ROW EXECUTE FUNCTION retailflow.guard_idempotency_completion();

                CREATE FUNCTION retailflow.require_completed_idempotency_claim() RETURNS trigger
                LANGUAGE plpgsql AS $complete_on_commit$
                BEGIN
                    IF EXISTS (
                        SELECT 1 FROM retailflow.idempotency_records
                        WHERE actor_user_id = NEW.actor_user_id AND store_id = NEW.store_id
                            AND operation = NEW.operation AND idempotency_key = NEW.idempotency_key AND status = 'processing'
                    ) THEN
                        RAISE EXCEPTION 'An idempotency claim must be completed in its original transaction'
                            USING ERRCODE = '23514', CONSTRAINT = 'tr_idempotency_records_complete_on_commit';
                    END IF;
                    RETURN NULL;
                END;
                $complete_on_commit$;

                CREATE CONSTRAINT TRIGGER tr_idempotency_records_complete_on_commit
                AFTER INSERT ON retailflow.idempotency_records DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW EXECUTE FUNCTION retailflow.require_completed_idempotency_claim();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "idempotency_records",
                schema: "retailflow");

            migrationBuilder.Sql("""
                DROP FUNCTION retailflow.require_completed_idempotency_claim();
                DROP FUNCTION retailflow.guard_idempotency_completion();
                """);

            migrationBuilder.DropUniqueConstraint(
                name: "uq_orders_store_creator",
                schema: "retailflow",
                table: "orders");
        }
    }
}
