using Microsoft.EntityFrameworkCore.Migrations;

namespace RetailFlow.Infrastructure.Persistence.Migrations;

public partial class AddStockReservations : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE retailflow.orders (
                id uuid NOT NULL,
                store_id uuid NOT NULL,
                created_by_user_id uuid NOT NULL,
                status character varying(16) NOT NULL,
                currency character varying(3) NOT NULL,
                total_amount numeric NOT NULL,
                created_at timestamp with time zone NOT NULL,
                expires_at timestamp with time zone NOT NULL,
                closed_at timestamp with time zone,
                closed_by_user_id uuid,
                CONSTRAINT pk_orders PRIMARY KEY (id),
                CONSTRAINT uq_orders_store UNIQUE (id, store_id),
                CONSTRAINT fk_orders_stores FOREIGN KEY (store_id) REFERENCES retailflow.stores (id) ON DELETE RESTRICT,
                CONSTRAINT fk_orders_created_by FOREIGN KEY (created_by_user_id) REFERENCES retailflow.users (id) ON DELETE RESTRICT,
                CONSTRAINT fk_orders_closed_by FOREIGN KEY (closed_by_user_id) REFERENCES retailflow.users (id) ON DELETE RESTRICT,
                CONSTRAINT ck_orders_expiry CHECK (expires_at > created_at),
                CONSTRAINT ck_orders_currency CHECK (currency COLLATE "C" = 'USD'),
                CONSTRAINT ck_orders_total CHECK (total_amount BETWEEN 0 AND 9999999999999999.99 AND total_amount = trunc(total_amount, 2)),
                CONSTRAINT ck_orders_lifecycle CHECK (
                    (status = 'pending' AND closed_at IS NULL AND closed_by_user_id IS NULL)
                    OR (status IN ('confirmed', 'cancelled') AND closed_at IS NOT NULL AND closed_by_user_id IS NOT NULL
                        AND closed_at >= created_at AND closed_at < expires_at)
                    OR (status = 'expired' AND closed_at IS NOT NULL AND closed_by_user_id IS NULL AND closed_at >= expires_at)
                )
            );

            CREATE INDEX ix_orders_store_id ON retailflow.orders (store_id);
            CREATE INDEX ix_orders_created_by_user_id ON retailflow.orders (created_by_user_id);
            CREATE INDEX ix_orders_closed_by_user_id ON retailflow.orders (closed_by_user_id);
            CREATE INDEX ix_orders_pending_expiry ON retailflow.orders (expires_at, id) WHERE status = 'pending';

            CREATE TABLE retailflow.order_items (
                order_id uuid NOT NULL,
                store_id uuid NOT NULL,
                product_id uuid NOT NULL,
                quantity integer NOT NULL,
                unit_price numeric NOT NULL,
                CONSTRAINT pk_order_items PRIMARY KEY (order_id, product_id),
                CONSTRAINT uq_order_items_store UNIQUE (order_id, store_id, product_id),
                CONSTRAINT fk_order_items_orders FOREIGN KEY (order_id, store_id) REFERENCES retailflow.orders (id, store_id) ON DELETE RESTRICT,
                CONSTRAINT fk_order_items_inventory FOREIGN KEY (store_id, product_id) REFERENCES retailflow.inventory (store_id, product_id) ON DELETE RESTRICT,
                CONSTRAINT ck_order_items_quantity CHECK (quantity > 0),
                CONSTRAINT ck_order_items_unit_price CHECK (unit_price BETWEEN 0 AND 9999999999.99 AND unit_price = trunc(unit_price, 2)),
                CONSTRAINT ck_order_items_line_total CHECK (quantity * unit_price <= 9999999999999999.99)
            );

            CREATE INDEX ix_order_items_inventory ON retailflow.order_items (store_id, product_id);

            CREATE TABLE retailflow.stock_reservations (
                order_id uuid NOT NULL,
                store_id uuid NOT NULL,
                product_id uuid NOT NULL,
                CONSTRAINT pk_stock_reservations PRIMARY KEY (order_id, product_id),
                CONSTRAINT fk_stock_reservations_orders FOREIGN KEY (order_id, store_id) REFERENCES retailflow.orders (id, store_id) ON DELETE RESTRICT,
                CONSTRAINT fk_stock_reservations_order_items FOREIGN KEY (order_id, store_id, product_id) REFERENCES retailflow.order_items (order_id, store_id, product_id) ON DELETE RESTRICT,
                CONSTRAINT fk_stock_reservations_inventory FOREIGN KEY (store_id, product_id) REFERENCES retailflow.inventory (store_id, product_id) ON DELETE RESTRICT
            );

            CREATE INDEX ix_stock_reservations_order_item ON retailflow.stock_reservations (order_id, store_id, product_id);
            CREATE INDEX ix_stock_reservations_inventory ON retailflow.stock_reservations (store_id, product_id);

            CREATE FUNCTION retailflow.preserve_order_lifecycle() RETURNS trigger LANGUAGE plpgsql AS $lifecycle$
            BEGIN
                IF (NEW.id, NEW.store_id, NEW.created_by_user_id, NEW.created_at, NEW.expires_at, NEW.currency, NEW.total_amount)
                    IS DISTINCT FROM
                   (OLD.id, OLD.store_id, OLD.created_by_user_id, OLD.created_at, OLD.expires_at, OLD.currency, OLD.total_amount) THEN
                    RAISE EXCEPTION 'Order creation data is immutable' USING ERRCODE = '23514';
                END IF;

                IF OLD.status <> 'pending' AND (NEW.status, NEW.closed_at, NEW.closed_by_user_id)
                    IS DISTINCT FROM (OLD.status, OLD.closed_at, OLD.closed_by_user_id) THEN
                    RAISE EXCEPTION 'A closed order cannot transition again' USING ERRCODE = '23514';
                END IF;

                RETURN NEW;
            END;
            $lifecycle$;

            CREATE TRIGGER tr_orders_preserve_lifecycle BEFORE UPDATE ON retailflow.orders
                FOR EACH ROW EXECUTE FUNCTION retailflow.preserve_order_lifecycle();

            CREATE FUNCTION retailflow.require_pending_reservation_order() RETURNS trigger LANGUAGE plpgsql AS $pending$
            DECLARE
                order_status text;
            BEGIN
                SELECT status INTO order_status FROM retailflow.orders
                    WHERE id = NEW.order_id AND store_id = NEW.store_id FOR SHARE;
                IF order_status IS NOT NULL AND order_status <> 'pending' THEN
                    RAISE EXCEPTION 'Only pending orders can receive reservations' USING ERRCODE = '23514';
                END IF;

                RETURN NEW;
            END;
            $pending$;

            CREATE TRIGGER tr_stock_reservations_pending_order BEFORE INSERT ON retailflow.stock_reservations
                FOR EACH ROW EXECUTE FUNCTION retailflow.require_pending_reservation_order();

            CREATE FUNCTION retailflow.reject_order_detail_mutation() RETURNS trigger LANGUAGE plpgsql AS $immutable$
            BEGIN
                RAISE EXCEPTION 'Order items and reservation links are immutable' USING ERRCODE = '23514';
            END;
            $immutable$;

            CREATE TRIGGER tr_order_items_immutable BEFORE UPDATE OR DELETE OR TRUNCATE ON retailflow.order_items
                FOR EACH STATEMENT EXECUTE FUNCTION retailflow.reject_order_detail_mutation();

            CREATE TRIGGER tr_stock_reservations_immutable BEFORE UPDATE OR DELETE OR TRUNCATE ON retailflow.stock_reservations
                FOR EACH STATEMENT EXECUTE FUNCTION retailflow.reject_order_detail_mutation();
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "stock_reservations", schema: "retailflow");
        migrationBuilder.DropTable(name: "order_items", schema: "retailflow");
        migrationBuilder.DropTable(name: "orders", schema: "retailflow");
        migrationBuilder.Sql("""
            DROP FUNCTION retailflow.reject_order_detail_mutation();
            DROP FUNCTION retailflow.require_pending_reservation_order();
            DROP FUNCTION retailflow.preserve_order_lifecycle();
            """);
    }
}
