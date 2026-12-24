-- Apply as retailflow_migrator after every successful migration.
-- Explicit table rights make newly introduced tables inaccessible until reviewed.
BEGIN;
REVOKE ALL ON ALL TABLES IN SCHEMA retailflow FROM PUBLIC, retailflow_api, retailflow_worker, retailflow_recovery, retailflow_rebuild;
REVOKE ALL ON ALL SEQUENCES IN SCHEMA retailflow FROM PUBLIC, retailflow_api, retailflow_worker, retailflow_recovery, retailflow_rebuild;
REVOKE ALL ON ALL FUNCTIONS IN SCHEMA retailflow FROM PUBLIC, retailflow_api, retailflow_worker, retailflow_recovery, retailflow_rebuild;
-- Table revokes do not remove independently granted column privileges.
DO $columns$
DECLARE obj record;
BEGIN
    FOR obj IN SELECT table_name, column_name FROM information_schema.columns WHERE table_schema = 'retailflow'
    LOOP
        EXECUTE format('REVOKE ALL (%I) ON retailflow.%I FROM PUBLIC, retailflow_api, retailflow_worker, retailflow_recovery, retailflow_rebuild',
            obj.column_name, obj.table_name);
    END LOOP;
END
$columns$;

GRANT SELECT, INSERT, UPDATE ON retailflow.stores, retailflow.products, retailflow.users,
    retailflow.store_memberships, retailflow.inventory, retailflow.orders, retailflow.idempotency_records TO retailflow_api;
GRANT SELECT, INSERT, DELETE ON retailflow.pending_user_access TO retailflow_api;
GRANT SELECT, INSERT ON retailflow.inventory_movements, retailflow.order_events, retailflow.order_items,
    retailflow.stock_reservations, retailflow.access_audit, retailflow.outbox_events TO retailflow_api;
GRANT SELECT ON retailflow.order_analytics TO retailflow_api;

GRANT SELECT ON retailflow.stores, retailflow.products, retailflow.orders, retailflow.order_items,
    retailflow.stock_reservations, retailflow.inventory, retailflow.order_analytics, retailflow.processed_messages,
    retailflow.outbox_events, retailflow.inventory_movements, retailflow.order_events TO retailflow_worker;
GRANT UPDATE (status, closed_at, closed_by_user_id) ON retailflow.orders TO retailflow_worker;
GRANT UPDATE (reserved, updated_at) ON retailflow.inventory TO retailflow_worker;
GRANT INSERT ON retailflow.inventory_movements, retailflow.order_events, retailflow.outbox_events,
    retailflow.processed_messages, retailflow.order_analytics TO retailflow_worker;
GRANT UPDATE (status, state_changed_at, completed_sales_amount, last_event_id) ON retailflow.order_analytics TO retailflow_worker;
GRANT UPDATE (claim_token, claimed_at, dispatch_after_at, quarantined_at, last_error_code, attempt_count, published_at)
    ON retailflow.outbox_events TO retailflow_worker;

GRANT SELECT ON retailflow.outbox_events TO retailflow_recovery;
GRANT UPDATE (dispatch_after_at, quarantined_at, last_error_code, attempt_count)
    ON retailflow.outbox_events TO retailflow_recovery;
GRANT SELECT ON retailflow.orders, retailflow.order_items, retailflow.stock_reservations,
    retailflow.inventory, retailflow.inventory_movements, retailflow.order_analytics, retailflow.outbox_events TO retailflow_rebuild;
GRANT INSERT, UPDATE, DELETE ON retailflow.order_analytics TO retailflow_rebuild;
GRANT SELECT, INSERT ON retailflow.analytics_rebuild_runs TO retailflow_rebuild;
COMMIT;
