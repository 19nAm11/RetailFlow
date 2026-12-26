BEGIN READ ONLY;
SET LOCAL statement_timeout = '5s';

WITH scoped AS (
    SELECT e.event_id, e.order_id, e.event_type, e.published_at, e.quarantined_at
    FROM retailflow.outbox_events AS e
    WHERE e.store_id = :'store'::uuid AND (
        e.order_id IN (:'cancelled'::uuid, :'confirmed'::uuid)
        OR e.event_id = (
            SELECT m.event_id FROM retailflow.inventory_movements AS m
            WHERE m.id = :'movement'::uuid AND m.store_id = :'store'::uuid
        )
    )
)
SELECT count(*) = 5
    AND count(*) FILTER (WHERE order_id = :'cancelled'::uuid AND event_type = 'order.reserved') = 1
    AND count(*) FILTER (WHERE order_id = :'cancelled'::uuid AND event_type = 'order.cancelled') = 1
    AND count(*) FILTER (WHERE order_id = :'confirmed'::uuid AND event_type = 'order.reserved') = 1
    AND count(*) FILTER (WHERE order_id = :'confirmed'::uuid AND event_type = 'order.confirmed') = 1
    AND count(*) FILTER (WHERE order_id IS NULL AND event_type = 'inventory.adjusted') = 1
    AND bool_and(published_at IS NOT NULL AND quarantined_at IS NULL
        AND EXISTS (SELECT 1 FROM retailflow.processed_messages AS p
            WHERE p.event_id = scoped.event_id AND p.consumer_name = 'retailflow.audit')
        AND (order_id IS NULL OR EXISTS (SELECT 1 FROM retailflow.processed_messages AS p
            WHERE p.event_id = scoped.event_id AND p.consumer_name = 'retailflow.analytics.orders')))
FROM scoped;

COMMIT;
