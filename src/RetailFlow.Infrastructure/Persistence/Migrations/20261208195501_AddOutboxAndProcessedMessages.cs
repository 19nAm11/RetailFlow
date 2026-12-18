using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddOutboxAndProcessedMessages : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "outbox_events",
                schema: "retailflow",
                columns: table => new
                {
                    event_id = table.Column<Guid>(type: "uuid", nullable: false),
                    aggregate_id = table.Column<Guid>(type: "uuid", nullable: false),
                    store_id = table.Column<Guid>(type: "uuid", nullable: false),
                    order_id = table.Column<Guid>(type: "uuid", nullable: true),
                    event_type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    schema_version = table.Column<int>(type: "integer", nullable: false),
                    payload = table.Column<string>(type: "jsonb", nullable: false),
                    occurred_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    dispatch_after_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    attempt_count = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    claim_token = table.Column<Guid>(type: "uuid", nullable: true),
                    claimed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    published_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    quarantined_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    last_error_code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_outbox_events", x => x.event_id);
                    table.UniqueConstraint("uq_outbox_events_store", x => new { x.event_id, x.store_id });
                    table.CheckConstraint("ck_outbox_events_attempts", "attempt_count >= 0");
                    table.CheckConstraint("ck_outbox_events_claim", "(claim_token IS NULL AND claimed_at IS NULL)\nOR (claim_token IS NOT NULL AND claim_token <> '00000000-0000-0000-0000-000000000000'\n    AND claimed_at IS NOT NULL AND claimed_at >= occurred_at AND dispatch_after_at > claimed_at\n    AND attempt_count > 0 AND published_at IS NULL AND quarantined_at IS NULL)");
                    table.CheckConstraint("ck_outbox_events_dispatch_time", "dispatch_after_at >= occurred_at");
                    table.CheckConstraint("ck_outbox_events_error_code", "last_error_code IS NULL OR last_error_code ~ '^[A-Za-z0-9][A-Za-z0-9_.-]*$'");
                    table.CheckConstraint("ck_outbox_events_event_id", "event_id <> '00000000-0000-0000-0000-000000000000'");
                    table.CheckConstraint("ck_outbox_events_payload_object", "jsonb_typeof(payload) = 'object'");
                    table.CheckConstraint("ck_outbox_events_publication", "published_at IS NULL OR (published_at >= occurred_at AND quarantined_at IS NULL\n    AND claim_token IS NULL AND attempt_count > 0)");
                    table.CheckConstraint("ck_outbox_events_quarantine", "quarantined_at IS NULL OR (quarantined_at >= occurred_at AND published_at IS NULL\n    AND claim_token IS NULL AND attempt_count > 0 AND last_error_code IS NOT NULL)");
                    table.CheckConstraint("ck_outbox_events_scope", "aggregate_id <> '00000000-0000-0000-0000-000000000000'\nAND ((event_type = 'inventory.adjusted' AND order_id IS NULL AND aggregate_id = store_id)\n    OR (event_type IN ('order.created', 'order.confirmed', 'order.cancelled', 'order.expired')\n        AND order_id IS NOT NULL AND aggregate_id = order_id))");
                    table.CheckConstraint("ck_outbox_events_version", "schema_version > 0");
                    table.ForeignKey(
                        name: "fk_outbox_events_orders",
                        columns: x => new { x.order_id, x.store_id },
                        principalSchema: "retailflow",
                        principalTable: "orders",
                        principalColumns: new[] { "id", "store_id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_outbox_events_stores",
                        column: x => x.store_id,
                        principalSchema: "retailflow",
                        principalTable: "stores",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "processed_messages",
                schema: "retailflow",
                columns: table => new
                {
                    consumer_name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C"),
                    event_id = table.Column<Guid>(type: "uuid", nullable: false),
                    event_type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    schema_version = table.Column<int>(type: "integer", nullable: false),
                    processed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    result_code = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_processed_messages", x => new { x.consumer_name, x.event_id });
                    table.CheckConstraint("ck_processed_messages_consumer_name", "consumer_name ~ '[^[:space:]]' AND consumer_name !~ '^[[:space:]]|[[:space:]]$'");
                    table.CheckConstraint("ck_processed_messages_event_id", "event_id <> '00000000-0000-0000-0000-000000000000'");
                    table.CheckConstraint("ck_processed_messages_event_type", "event_type ~ '[^[:space:]]'");
                    table.CheckConstraint("ck_processed_messages_result_code", "result_code ~ '[^[:space:]]'");
                    table.CheckConstraint("ck_processed_messages_version", "schema_version > 0");
                });

            migrationBuilder.CreateIndex(
                name: "ix_outbox_events_dispatch",
                schema: "retailflow",
                table: "outbox_events",
                columns: new[] { "dispatch_after_at", "event_id" },
                filter: "published_at IS NULL AND quarantined_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_outbox_events_order_store",
                schema: "retailflow",
                table: "outbox_events",
                columns: new[] { "order_id", "store_id" });

            migrationBuilder.CreateIndex(
                name: "ix_outbox_events_store_id",
                schema: "retailflow",
                table: "outbox_events",
                column: "store_id");

            migrationBuilder.CreateIndex(
                name: "ux_outbox_events_order_created",
                schema: "retailflow",
                table: "outbox_events",
                column: "order_id",
                unique: true,
                filter: "event_type = 'order.created'");

            migrationBuilder.CreateIndex(
                name: "ux_outbox_events_order_terminal",
                schema: "retailflow",
                table: "outbox_events",
                column: "order_id",
                unique: true,
                filter: "event_type IN ('order.confirmed', 'order.cancelled', 'order.expired')");

            migrationBuilder.Sql("""
                CREATE FUNCTION retailflow.reject_outbox_envelope_update() RETURNS trigger
                LANGUAGE plpgsql AS $immutable$
                BEGIN
                    RAISE EXCEPTION 'Outbox event envelopes are immutable' USING ERRCODE = '23514';
                END;
                $immutable$;

                CREATE TRIGGER tr_outbox_events_preserve_envelope
                BEFORE UPDATE ON retailflow.outbox_events FOR EACH ROW
                WHEN ((NEW.event_id, NEW.aggregate_id, NEW.store_id, NEW.order_id, NEW.event_type, NEW.schema_version, NEW.payload, NEW.occurred_at)
                    IS DISTINCT FROM
                      (OLD.event_id, OLD.aggregate_id, OLD.store_id, OLD.order_id, OLD.event_type, OLD.schema_version, OLD.payload, OLD.occurred_at))
                EXECUTE FUNCTION retailflow.reject_outbox_envelope_update();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "outbox_events",
                schema: "retailflow");

            migrationBuilder.DropTable(
                name: "processed_messages",
                schema: "retailflow");

            migrationBuilder.Sql("DROP FUNCTION retailflow.reject_outbox_envelope_update();");
        }
    }
}
