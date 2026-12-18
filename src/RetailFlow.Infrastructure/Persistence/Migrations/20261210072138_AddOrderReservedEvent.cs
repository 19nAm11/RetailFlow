using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddOrderReservedEvent : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ux_outbox_events_order_created",
                schema: "retailflow",
                table: "outbox_events");

            migrationBuilder.DropCheckConstraint(
                name: "ck_outbox_events_scope",
                schema: "retailflow",
                table: "outbox_events");

            migrationBuilder.CreateIndex(
                name: "ux_outbox_events_order_created",
                schema: "retailflow",
                table: "outbox_events",
                column: "order_id",
                unique: true,
                filter: "event_type IN ('order.created', 'order.reserved')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_outbox_events_scope",
                schema: "retailflow",
                table: "outbox_events",
                sql: "aggregate_id <> '00000000-0000-0000-0000-000000000000'\nAND ((event_type = 'inventory.adjusted' AND order_id IS NULL AND aggregate_id = store_id)\n    OR (event_type IN ('order.created', 'order.reserved', 'order.confirmed', 'order.cancelled', 'order.expired')\n        AND order_id IS NOT NULL AND aggregate_id = order_id))");

            UpdateMovementLinkCheck(migrationBuilder, "linked_type IN ('order.created', 'order.reserved')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER TABLE retailflow.outbox_events DISABLE TRIGGER tr_outbox_events_preserve_envelope;
                UPDATE retailflow.outbox_events SET event_type = 'order.created' WHERE event_type = 'order.reserved';
                ALTER TABLE retailflow.outbox_events ENABLE TRIGGER tr_outbox_events_preserve_envelope;
                """);

            migrationBuilder.DropIndex(
                name: "ux_outbox_events_order_created",
                schema: "retailflow",
                table: "outbox_events");

            migrationBuilder.DropCheckConstraint(
                name: "ck_outbox_events_scope",
                schema: "retailflow",
                table: "outbox_events");

            migrationBuilder.CreateIndex(
                name: "ux_outbox_events_order_created",
                schema: "retailflow",
                table: "outbox_events",
                column: "order_id",
                unique: true,
                filter: "event_type = 'order.created'");

            migrationBuilder.AddCheckConstraint(
                name: "ck_outbox_events_scope",
                schema: "retailflow",
                table: "outbox_events",
                sql: "aggregate_id <> '00000000-0000-0000-0000-000000000000'\nAND ((event_type = 'inventory.adjusted' AND order_id IS NULL AND aggregate_id = store_id)\n    OR (event_type IN ('order.created', 'order.confirmed', 'order.cancelled', 'order.expired')\n        AND order_id IS NOT NULL AND aggregate_id = order_id))");

            UpdateMovementLinkCheck(migrationBuilder, "linked_type = 'order.created'");
        }

        private static void UpdateMovementLinkCheck(MigrationBuilder migrationBuilder, string reservationEvent) =>
            migrationBuilder.Sql($$"""
                CREATE OR REPLACE FUNCTION retailflow.check_inventory_movement_links() RETURNS trigger
                LANGUAGE plpgsql AS $movement_links$
                DECLARE
                    linked_order uuid;
                    linked_type text;
                    item_quantity integer;
                BEGIN
                    SELECT order_id, event_type INTO linked_order, linked_type
                    FROM retailflow.outbox_events WHERE event_id = NEW.event_id AND store_id = NEW.store_id;
                    IF NOT FOUND THEN
                        RETURN NEW;
                    END IF;

                    IF linked_order IS DISTINCT FROM NEW.order_id OR NOT (
                        (linked_type = 'inventory.adjusted' AND NEW.kind IN ('receipt', 'correction'))
                        OR ({{reservationEvent}} AND NEW.kind = 'reserve')
                        OR (linked_type = 'order.confirmed' AND NEW.kind = 'confirm')
                        OR (linked_type = 'order.cancelled' AND NEW.kind = 'release' AND NEW.actor_user_id IS NOT NULL)
                        OR (linked_type = 'order.expired' AND NEW.kind = 'release' AND NEW.worker_name IS NOT NULL)
                    ) THEN
                        RAISE EXCEPTION 'Inventory movement must match the order and type of its outbox event'
                            USING ERRCODE = '23514', CONSTRAINT = 'tr_inventory_movements_check_links';
                    END IF;

                    IF NEW.order_id IS NOT NULL THEN
                        SELECT quantity INTO item_quantity FROM retailflow.order_items
                        WHERE order_id = NEW.order_id AND store_id = NEW.store_id AND product_id = NEW.product_id;
                        IF FOUND AND abs(NEW.reserved_after::bigint - NEW.reserved_before) <> item_quantity THEN
                            RAISE EXCEPTION 'Inventory movement quantity must match its order item'
                                USING ERRCODE = '23514', CONSTRAINT = 'tr_inventory_movements_check_links';
                        END IF;
                    END IF;

                    RETURN NEW;
                END;
                $movement_links$;
                """);
    }
}
