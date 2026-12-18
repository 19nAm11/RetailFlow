using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddOrderEventHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "order_events",
                schema: "retailflow",
                columns: table => new
                {
                    order_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sequence = table.Column<short>(type: "smallint", nullable: false),
                    event_type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    occurred_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    actor_user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    process_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    correlation_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_order_events", x => new { x.order_id, x.sequence });
                    table.CheckConstraint("ck_order_events_actor", "(event_type = 'order.expired' AND actor_user_id IS NULL AND process_name IS NOT NULL AND btrim(process_name) <> '')\nOR (event_type <> 'order.expired' AND actor_user_id IS NOT NULL AND process_name IS NULL)");
                    table.CheckConstraint("ck_order_events_correlation", "correlation_id <> '00000000-0000-0000-0000-000000000000'");
                    table.CheckConstraint("ck_order_events_sequence", "(sequence = 1 AND event_type = 'order.reserved')\nOR (sequence = 2 AND event_type IN ('order.confirmed', 'order.cancelled', 'order.expired'))");
                    table.ForeignKey(
                        name: "fk_order_events_orders",
                        column: x => x.order_id,
                        principalSchema: "retailflow",
                        principalTable: "orders",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_order_events_users",
                        column: x => x.actor_user_id,
                        principalSchema: "retailflow",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_order_events_actor",
                schema: "retailflow",
                table: "order_events",
                column: "actor_user_id");

            // Order state owns the history. Use retained audit data to recover the original correlation when available.
            migrationBuilder.Sql("""
                WITH transitions AS (
                    SELECT id AS order_id, 1 AS sequence, 'order.reserved' AS event_type, created_at AS occurred_at,
                        created_by_user_id AS actor_user_id, 'reserve' AS movement_kind
                    FROM retailflow.orders
                    UNION ALL
                    SELECT id, 2, 'order.' || status, closed_at, closed_by_user_id,
                        CASE WHEN status = 'confirmed' THEN 'confirm' ELSE 'release' END
                    FROM retailflow.orders
                    WHERE status <> 'pending'
                )
                INSERT INTO retailflow.order_events (order_id, sequence, event_type, occurred_at, actor_user_id, process_name, correlation_id)
                SELECT t.order_id, t.sequence, t.event_type, t.occurred_at, t.actor_user_id,
                    CASE WHEN t.event_type = 'order.expired' THEN COALESCE(movement.worker_name, 'order-expiry') END,
                    COALESCE(envelope.correlation_id, movement.correlation_id)
                FROM transitions t
                LEFT JOIN LATERAL (
                    SELECT m.correlation_id, m.worker_name
                    FROM retailflow.inventory_movements m
                    WHERE m.order_id = t.order_id AND m.kind = t.movement_kind AND m.occurred_at = t.occurred_at
                        AND m.actor_user_id IS NOT DISTINCT FROM t.actor_user_id
                    ORDER BY m.product_id, m.id
                    LIMIT 1
                ) movement ON true
                LEFT JOIN LATERAL (
                    SELECT NULLIF((e.payload ->> 'correlationId')::uuid, '00000000-0000-0000-0000-000000000000') AS correlation_id
                    FROM retailflow.outbox_events e
                    WHERE e.order_id = t.order_id AND e.occurred_at = t.occurred_at
                        AND (e.event_type = t.event_type OR (t.sequence = 1 AND e.event_type = 'order.created'))
                        AND (e.payload ->> 'correlationId') ~* '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'
                    ORDER BY (e.event_type = t.event_type) DESC, e.event_id
                    LIMIT 1
                ) envelope ON true;

                CREATE FUNCTION retailflow.validate_order_event_transition() RETURNS trigger
                LANGUAGE plpgsql AS $order_history$
                BEGIN
                    IF NEW.correlation_id IS NULL THEN
                        RAISE EXCEPTION 'New order events require a correlation identifier'
                            USING ERRCODE = '23514', CONSTRAINT = 'ck_order_events_correlation';
                    END IF;

                    IF NOT EXISTS (
                        SELECT 1 FROM retailflow.orders o WHERE o.id = NEW.order_id
                            AND ((NEW.sequence = 1 AND NEW.occurred_at = o.created_at
                                    AND NEW.actor_user_id IS NOT DISTINCT FROM o.created_by_user_id)
                                OR (NEW.sequence = 2 AND NEW.event_type = 'order.' || o.status AND NEW.occurred_at = o.closed_at
                                    AND NEW.actor_user_id IS NOT DISTINCT FROM o.closed_by_user_id))
                    ) THEN
                        RAISE EXCEPTION 'Order event does not match the committed transition'
                            USING ERRCODE = '23514', CONSTRAINT = 'ck_order_events_transition';
                    END IF;
                    RETURN NEW;
                END;
                $order_history$;

                CREATE CONSTRAINT TRIGGER tr_order_events_validate_transition
                    AFTER INSERT ON retailflow.order_events DEFERRABLE INITIALLY DEFERRED
                    FOR EACH ROW EXECUTE FUNCTION retailflow.validate_order_event_transition();

                CREATE TRIGGER tr_order_events_append_only BEFORE UPDATE OR DELETE OR TRUNCATE ON retailflow.order_events
                    FOR EACH STATEMENT EXECUTE FUNCTION retailflow.reject_retained_history_change();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "order_events",
                schema: "retailflow");
            migrationBuilder.Sql("DROP FUNCTION retailflow.validate_order_event_transition();");
        }
    }
}
