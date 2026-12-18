using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class HardenSchemaIntegrity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_orders_store_id",
                schema: "retailflow",
                table: "orders");

            migrationBuilder.DropCheckConstraint(
                name: "ck_inventory_movements_kind_deltas",
                schema: "retailflow",
                table: "inventory_movements");

            migrationBuilder.RenameIndex(
                name: "IX_inventory_movements_actor_user_id",
                schema: "retailflow",
                table: "inventory_movements",
                newName: "ix_inventory_movements_actor_user_id");

            migrationBuilder.AddColumn<Guid>(
                name: "event_id",
                schema: "retailflow",
                table: "inventory_movements",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "order_id",
                schema: "retailflow",
                table: "inventory_movements",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_users_created_history",
                schema: "retailflow",
                table: "users",
                columns: new[] { "created_at", "id" },
                descending: new bool[0]);

            migrationBuilder.AddCheckConstraint(
                name: "ck_products_id",
                schema: "retailflow",
                table: "products",
                sql: "id <> '00000000-0000-0000-0000-000000000000'");

            migrationBuilder.CreateIndex(
                name: "ix_orders_store_history",
                schema: "retailflow",
                table: "orders",
                columns: new[] { "store_id", "created_at", "id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "ix_orders_store_status_history",
                schema: "retailflow",
                table: "orders",
                columns: new[] { "store_id", "status", "created_at", "id" },
                descending: new[] { false, false, true, true });

            migrationBuilder.AddCheckConstraint(
                name: "ck_orders_id",
                schema: "retailflow",
                table: "orders",
                sql: "id <> '00000000-0000-0000-0000-000000000000'");

            migrationBuilder.CreateIndex(
                name: "ix_inventory_movements_event",
                schema: "retailflow",
                table: "inventory_movements",
                columns: new[] { "event_id", "store_id" },
                filter: "event_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_inventory_movements_order_item",
                schema: "retailflow",
                table: "inventory_movements",
                columns: new[] { "order_id", "store_id", "product_id" },
                filter: "order_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_inventory_movements_store_history",
                schema: "retailflow",
                table: "inventory_movements",
                columns: new[] { "store_id", "occurred_at", "id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "ux_inventory_movements_reserve",
                schema: "retailflow",
                table: "inventory_movements",
                columns: new[] { "order_id", "product_id" },
                unique: true,
                filter: "order_id IS NOT NULL AND kind = 'reserve'");

            migrationBuilder.CreateIndex(
                name: "ux_inventory_movements_terminal",
                schema: "retailflow",
                table: "inventory_movements",
                columns: new[] { "order_id", "product_id" },
                unique: true,
                filter: "order_id IS NOT NULL AND kind IN ('confirm', 'release')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_inventory_movements_id",
                schema: "retailflow",
                table: "inventory_movements",
                sql: "id <> '00000000-0000-0000-0000-000000000000'");

            migrationBuilder.AddCheckConstraint(
                name: "ck_inventory_movements_kind_deltas",
                schema: "retailflow",
                table: "inventory_movements",
                sql: "(kind = 'receipt' AND on_hand_after > on_hand_before AND reserved_after = reserved_before)\nOR (kind = 'correction' AND on_hand_after <> on_hand_before AND reserved_after = reserved_before)\nOR (kind = 'confirm' AND reserved_after < reserved_before\n    AND on_hand_before::bigint - on_hand_after = reserved_before::bigint - reserved_after)\nOR (kind = 'release' AND on_hand_after = on_hand_before AND reserved_after < reserved_before)\nOR (kind = 'reserve' AND on_hand_after = on_hand_before AND reserved_after > reserved_before)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_inventory_movements_links",
                schema: "retailflow",
                table: "inventory_movements",
                sql: "(event_id IS NULL AND order_id IS NULL AND kind <> 'reserve')\nOR (event_id IS NOT NULL AND ((kind IN ('receipt', 'correction') AND order_id IS NULL)\n    OR (kind IN ('reserve', 'confirm', 'release') AND order_id IS NOT NULL)))");

            migrationBuilder.AddCheckConstraint(
                name: "ck_access_audit_action_outcome",
                schema: "retailflow",
                table: "access_audit",
                sql: "action ~ '[^[:space:]]' AND outcome ~ '[^[:space:]]'");

            migrationBuilder.AddCheckConstraint(
                name: "ck_access_audit_details",
                schema: "retailflow",
                table: "access_audit",
                sql: "jsonb_typeof(details) = 'object'");

            migrationBuilder.AddCheckConstraint(
                name: "ck_access_audit_id",
                schema: "retailflow",
                table: "access_audit",
                sql: "id <> '00000000-0000-0000-0000-000000000000'");

            migrationBuilder.AddCheckConstraint(
                name: "ck_access_audit_membership_store",
                schema: "retailflow",
                table: "access_audit",
                sql: "action NOT LIKE 'membership.%' OR store_id IS NOT NULL");

            migrationBuilder.AddForeignKey(
                name: "fk_inventory_movements_order_item",
                schema: "retailflow",
                table: "inventory_movements",
                columns: new[] { "order_id", "store_id", "product_id" },
                principalSchema: "retailflow",
                principalTable: "order_items",
                principalColumns: new[] { "order_id", "store_id", "product_id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_inventory_movements_outbox_event",
                schema: "retailflow",
                table: "inventory_movements",
                columns: new[] { "event_id", "store_id" },
                principalSchema: "retailflow",
                principalTable: "outbox_events",
                principalColumns: new[] { "event_id", "store_id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.Sql("""
                CREATE FUNCTION retailflow.check_inventory_movement_links() RETURNS trigger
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
                        OR (linked_type = 'order.created' AND NEW.kind = 'reserve')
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

                CREATE TRIGGER tr_inventory_movements_check_links BEFORE INSERT ON retailflow.inventory_movements
                FOR EACH ROW WHEN (NEW.event_id IS NOT NULL) EXECUTE FUNCTION retailflow.check_inventory_movement_links();

                CREATE FUNCTION retailflow.reject_retained_history_change() RETURNS trigger
                LANGUAGE plpgsql AS $retained_history$
                BEGIN
                    RAISE EXCEPTION 'This operation would modify retained history in %', TG_TABLE_NAME USING ERRCODE = '23514';
                END;
                $retained_history$;

                CREATE TRIGGER tr_access_audit_append_only BEFORE UPDATE OR DELETE OR TRUNCATE ON retailflow.access_audit
                FOR EACH STATEMENT EXECUTE FUNCTION retailflow.reject_retained_history_change();

                CREATE TRIGGER tr_outbox_events_retain_unpublished BEFORE DELETE ON retailflow.outbox_events
                FOR EACH ROW WHEN (OLD.published_at IS NULL) EXECUTE FUNCTION retailflow.reject_retained_history_change();

                CREATE TRIGGER tr_outbox_events_protect_truncate BEFORE TRUNCATE ON retailflow.outbox_events
                FOR EACH STATEMENT EXECUTE FUNCTION retailflow.reject_retained_history_change();

                CREATE TRIGGER tr_idempotency_records_retain_order_bindings BEFORE DELETE ON retailflow.idempotency_records
                FOR EACH ROW WHEN (OLD.order_id IS NOT NULL) EXECUTE FUNCTION retailflow.reject_retained_history_change();

                CREATE TRIGGER tr_idempotency_records_protect_truncate BEFORE TRUNCATE ON retailflow.idempotency_records
                FOR EACH STATEMENT EXECUTE FUNCTION retailflow.reject_retained_history_change();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                LOCK TABLE retailflow.inventory_movements IN ACCESS EXCLUSIVE MODE;
                DO $guard_downgrade$
                BEGIN
                    IF EXISTS (SELECT 1 FROM retailflow.inventory_movements WHERE event_id IS NOT NULL OR order_id IS NOT NULL) THEN
                        RAISE EXCEPTION 'Downgrading would discard inventory movement history links' USING ERRCODE = '23514';
                    END IF;
                END;
                $guard_downgrade$;

                DROP TRIGGER tr_inventory_movements_check_links ON retailflow.inventory_movements;
                DROP FUNCTION retailflow.check_inventory_movement_links();
                DROP TRIGGER tr_access_audit_append_only ON retailflow.access_audit;
                DROP TRIGGER tr_outbox_events_retain_unpublished ON retailflow.outbox_events;
                DROP TRIGGER tr_outbox_events_protect_truncate ON retailflow.outbox_events;
                DROP TRIGGER tr_idempotency_records_retain_order_bindings ON retailflow.idempotency_records;
                DROP TRIGGER tr_idempotency_records_protect_truncate ON retailflow.idempotency_records;
                DROP FUNCTION retailflow.reject_retained_history_change();
                """);

            migrationBuilder.DropForeignKey(
                name: "fk_inventory_movements_order_item",
                schema: "retailflow",
                table: "inventory_movements");

            migrationBuilder.DropForeignKey(
                name: "fk_inventory_movements_outbox_event",
                schema: "retailflow",
                table: "inventory_movements");

            migrationBuilder.DropIndex(
                name: "ix_users_created_history",
                schema: "retailflow",
                table: "users");

            migrationBuilder.DropCheckConstraint(
                name: "ck_products_id",
                schema: "retailflow",
                table: "products");

            migrationBuilder.DropIndex(
                name: "ix_orders_store_history",
                schema: "retailflow",
                table: "orders");

            migrationBuilder.DropIndex(
                name: "ix_orders_store_status_history",
                schema: "retailflow",
                table: "orders");

            migrationBuilder.DropCheckConstraint(
                name: "ck_orders_id",
                schema: "retailflow",
                table: "orders");

            migrationBuilder.DropIndex(
                name: "ix_inventory_movements_event",
                schema: "retailflow",
                table: "inventory_movements");

            migrationBuilder.DropIndex(
                name: "ix_inventory_movements_order_item",
                schema: "retailflow",
                table: "inventory_movements");

            migrationBuilder.DropIndex(
                name: "ix_inventory_movements_store_history",
                schema: "retailflow",
                table: "inventory_movements");

            migrationBuilder.DropIndex(
                name: "ux_inventory_movements_reserve",
                schema: "retailflow",
                table: "inventory_movements");

            migrationBuilder.DropIndex(
                name: "ux_inventory_movements_terminal",
                schema: "retailflow",
                table: "inventory_movements");

            migrationBuilder.DropCheckConstraint(
                name: "ck_inventory_movements_id",
                schema: "retailflow",
                table: "inventory_movements");

            migrationBuilder.DropCheckConstraint(
                name: "ck_inventory_movements_kind_deltas",
                schema: "retailflow",
                table: "inventory_movements");

            migrationBuilder.DropCheckConstraint(
                name: "ck_inventory_movements_links",
                schema: "retailflow",
                table: "inventory_movements");

            migrationBuilder.DropCheckConstraint(
                name: "ck_access_audit_action_outcome",
                schema: "retailflow",
                table: "access_audit");

            migrationBuilder.DropCheckConstraint(
                name: "ck_access_audit_details",
                schema: "retailflow",
                table: "access_audit");

            migrationBuilder.DropCheckConstraint(
                name: "ck_access_audit_id",
                schema: "retailflow",
                table: "access_audit");

            migrationBuilder.DropCheckConstraint(
                name: "ck_access_audit_membership_store",
                schema: "retailflow",
                table: "access_audit");

            migrationBuilder.DropColumn(
                name: "event_id",
                schema: "retailflow",
                table: "inventory_movements");

            migrationBuilder.DropColumn(
                name: "order_id",
                schema: "retailflow",
                table: "inventory_movements");

            migrationBuilder.RenameIndex(
                name: "ix_inventory_movements_actor_user_id",
                schema: "retailflow",
                table: "inventory_movements",
                newName: "IX_inventory_movements_actor_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_orders_store_id",
                schema: "retailflow",
                table: "orders",
                column: "store_id");

            migrationBuilder.AddCheckConstraint(
                name: "ck_inventory_movements_kind_deltas",
                schema: "retailflow",
                table: "inventory_movements",
                sql: "(kind = 'receipt' AND on_hand_after > on_hand_before AND reserved_after = reserved_before)\nOR (kind = 'correction' AND on_hand_after <> on_hand_before AND reserved_after = reserved_before)\nOR (kind = 'confirm' AND reserved_after < reserved_before\n    AND on_hand_before::bigint - on_hand_after = reserved_before::bigint - reserved_after)\nOR (kind = 'release' AND on_hand_after = on_hand_before AND reserved_after < reserved_before)");
        }
    }
}
