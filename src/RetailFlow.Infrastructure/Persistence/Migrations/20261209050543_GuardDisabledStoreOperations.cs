using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class GuardDisabledStoreOperations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // xmin is managed by PostgreSQL and already exists on every row.
            migrationBuilder.Sql("""
                CREATE FUNCTION retailflow.require_active_store_for_operations() RETURNS trigger LANGUAGE plpgsql AS $active$
                DECLARE
                    store_active boolean;
                BEGIN
                    SELECT is_active INTO store_active FROM retailflow.stores
                        WHERE id = NEW.store_id FOR SHARE;

                    IF store_active IS FALSE THEN
                        RAISE EXCEPTION 'Store is disabled for operational writes'
                            USING ERRCODE = '23514', CONSTRAINT = 'ck_store_active_for_operations';
                    END IF;

                    RETURN NEW;
                END;
                $active$;

                CREATE TRIGGER tr_orders_require_active_store_on_insert BEFORE INSERT ON retailflow.orders
                    FOR EACH ROW EXECUTE FUNCTION retailflow.require_active_store_for_operations();

                CREATE TRIGGER tr_orders_require_active_store_on_manual_close BEFORE UPDATE OF status ON retailflow.orders
                    FOR EACH ROW WHEN (OLD.status IS DISTINCT FROM NEW.status AND NEW.status IN ('confirmed', 'cancelled'))
                    EXECUTE FUNCTION retailflow.require_active_store_for_operations();

                CREATE TRIGGER tr_inventory_movements_require_active_store_on_adjustment BEFORE INSERT ON retailflow.inventory_movements
                    FOR EACH ROW WHEN (NEW.kind IN ('receipt', 'correction'))
                    EXECUTE FUNCTION retailflow.require_active_store_for_operations();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER tr_inventory_movements_require_active_store_on_adjustment ON retailflow.inventory_movements;
                DROP TRIGGER tr_orders_require_active_store_on_manual_close ON retailflow.orders;
                DROP TRIGGER tr_orders_require_active_store_on_insert ON retailflow.orders;
                DROP FUNCTION retailflow.require_active_store_for_operations();
                """);
        }
    }
}
