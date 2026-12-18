using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace RetailFlow.Infrastructure.Persistence.Migrations;

[DbContext(typeof(RetailFlowDbContext))]
[Migration("20261212230000_SealCommittedOrderChildren")]
public sealed class SealCommittedOrderChildren : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE retailflow.orders ADD COLUMN creation_transaction_id xid8;

        CREATE FUNCTION retailflow.stamp_order_creation_transaction() RETURNS trigger
        LANGUAGE plpgsql AS $stamp$
        BEGIN
            IF TG_OP = 'UPDATE' THEN
                RAISE EXCEPTION 'The order creation transaction is immutable'
                    USING ERRCODE = '23514', CONSTRAINT = 'ck_orders_creation_transaction_immutable';
            END IF;

            NEW.creation_transaction_id := pg_current_xact_id();
            RETURN NEW;
        END;
        $stamp$;

        CREATE TRIGGER tr_orders_stamp_creation_transaction
        BEFORE INSERT OR UPDATE OF creation_transaction_id ON retailflow.orders
        FOR EACH ROW EXECUTE FUNCTION retailflow.stamp_order_creation_transaction();

        CREATE FUNCTION retailflow.require_order_creation_transaction() RETURNS trigger
        LANGUAGE plpgsql AS $children$
        BEGIN
            IF NOT EXISTS (
                SELECT 1 FROM retailflow.orders
                WHERE id = NEW.order_id AND store_id = NEW.store_id
                    AND creation_transaction_id = pg_current_xact_id()
            ) THEN
                RAISE EXCEPTION 'Order items and reservations must be inserted in the order creation transaction'
                    USING ERRCODE = '23514', CONSTRAINT = 'ck_order_children_creation_transaction';
            END IF;

            RETURN NEW;
        END;
        $children$;

        CREATE CONSTRAINT TRIGGER tr_order_items_sealed_on_commit
        AFTER INSERT ON retailflow.order_items DEFERRABLE INITIALLY DEFERRED
        FOR EACH ROW EXECUTE FUNCTION retailflow.require_order_creation_transaction();

        CREATE CONSTRAINT TRIGGER tr_stock_reservations_sealed_on_commit
        AFTER INSERT ON retailflow.stock_reservations DEFERRABLE INITIALLY DEFERRED
        FOR EACH ROW EXECUTE FUNCTION retailflow.require_order_creation_transaction();
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TRIGGER tr_stock_reservations_sealed_on_commit ON retailflow.stock_reservations;
        DROP TRIGGER tr_order_items_sealed_on_commit ON retailflow.order_items;
        DROP FUNCTION retailflow.require_order_creation_transaction();
        DROP TRIGGER tr_orders_stamp_creation_transaction ON retailflow.orders;
        DROP FUNCTION retailflow.stamp_order_creation_transaction();
        ALTER TABLE retailflow.orders DROP COLUMN creation_transaction_id;
        """);
}
