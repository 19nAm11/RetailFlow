using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class GuardInactiveProductReservations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // xmin is PostgreSQL's existing system column and needs no DDL.
            migrationBuilder.Sql("""
                CREATE FUNCTION retailflow.require_active_product_for_reservation() RETURNS trigger LANGUAGE plpgsql AS $active$
                DECLARE
                    product_active boolean;
                BEGIN
                    SELECT is_active INTO product_active FROM retailflow.products
                        WHERE id = NEW.product_id FOR SHARE;

                    IF product_active IS FALSE THEN
                        RAISE EXCEPTION 'Product is inactive for new order reservations'
                            USING ERRCODE = '23514', CONSTRAINT = 'ck_product_active_for_reservation';
                    END IF;

                    RETURN NEW;
                END;
                $active$;

                CREATE TRIGGER tr_order_items_require_active_product BEFORE INSERT ON retailflow.order_items
                    FOR EACH ROW EXECUTE FUNCTION retailflow.require_active_product_for_reservation();

                CREATE TRIGGER tr_stock_reservations_require_active_product BEFORE INSERT ON retailflow.stock_reservations
                    FOR EACH ROW EXECUTE FUNCTION retailflow.require_active_product_for_reservation();

                CREATE TRIGGER tr_inventory_movements_require_active_product_on_reserve BEFORE INSERT ON retailflow.inventory_movements
                    FOR EACH ROW WHEN (NEW.kind = 'reserve') EXECUTE FUNCTION retailflow.require_active_product_for_reservation();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER tr_inventory_movements_require_active_product_on_reserve ON retailflow.inventory_movements;
                DROP TRIGGER tr_stock_reservations_require_active_product ON retailflow.stock_reservations;
                DROP TRIGGER tr_order_items_require_active_product ON retailflow.order_items;
                DROP FUNCTION retailflow.require_active_product_for_reservation();
                """);
        }
    }
}
