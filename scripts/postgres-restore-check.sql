\set ON_ERROR_STOP on
BEGIN READ ONLY;
SET LOCAL statement_timeout = '60s';
SET LOCAL lock_timeout = '2s';
SET LOCAL timezone = 'UTC';

WITH held AS (
    SELECT r.store_id, r.product_id, sum(i.quantity) AS units
    FROM retailflow.stock_reservations r
    JOIN retailflow.orders o ON (o.id, o.store_id) = (r.order_id, r.store_id)
    JOIN retailflow.order_items i ON (i.order_id, i.store_id, i.product_id) = (r.order_id, r.store_id, r.product_id)
    WHERE o.status = 'pending'
    GROUP BY r.store_id, r.product_id
), totals AS (
    SELECT o.id, o.status, o.total_amount, count(i.order_id) AS lines,
           coalesce(sum(i.quantity * i.unit_price), 0) AS line_total
    FROM retailflow.orders o
    LEFT JOIN retailflow.order_items i ON (i.order_id, i.store_id) = (o.id, o.store_id)
    GROUP BY o.id, o.status, o.total_amount
), representative AS (
    SELECT jsonb_build_object(
        'inventory', (SELECT jsonb_agg(to_jsonb(b) ORDER BY b.store_id, b.product_id)
                      FROM (SELECT * FROM retailflow.inventory ORDER BY store_id, product_id LIMIT 50) b),
        'orders', (SELECT jsonb_agg(to_jsonb(o) ORDER BY o.id)
                   FROM (SELECT * FROM retailflow.orders ORDER BY id LIMIT 50) o),
        'lines', (SELECT jsonb_agg(to_jsonb(i) ORDER BY i.order_id, i.product_id)
                  FROM (SELECT * FROM retailflow.order_items ORDER BY order_id, product_id LIMIT 50) i)
    ) AS rows
)
SELECT jsonb_build_object(
    'postgresVersion', current_setting('server_version'),
    'migrations', (SELECT coalesce(jsonb_agg("MigrationId" ORDER BY "MigrationId"), '[]')
                   FROM retailflow.__ef_migrations_history),
    'inventoryChecks', (SELECT count(*) FROM pg_constraint
                        WHERE conrelid = 'retailflow.inventory'::regclass AND contype = 'c' AND convalidated
                          AND conname IN ('ck_inventory_on_hand_nonnegative', 'ck_inventory_reserved_nonnegative',
                                          'ck_inventory_reserved_within_on_hand', 'ck_inventory_reorder_threshold_nonnegative')),
    'stores', (SELECT count(*) FROM retailflow.stores),
    'products', (SELECT count(*) FROM retailflow.products),
    'inventory', (SELECT count(*) FROM retailflow.inventory),
    'orders', (SELECT count(*) FROM totals),
    'orderLines', (SELECT count(*) FROM retailflow.order_items),
    'reservations', (SELECT count(*) FROM retailflow.stock_reservations),
    'movements', (SELECT count(*) FROM retailflow.inventory_movements),
    'outboxEvents', (SELECT count(*) FROM retailflow.outbox_events),
    'consumerReceipts', (SELECT count(*) FROM retailflow.processed_messages),
    'confirmedSales', (SELECT coalesce(sum(line_total), 0) FROM totals WHERE status = 'confirmed'),
    'inventoryViolations', (SELECT count(*) FROM retailflow.inventory b
                            WHERE on_hand < 0 OR reserved < 0 OR reserved > on_hand OR reorder_threshold < 0),
    'reservationMismatches', (SELECT count(*) FROM retailflow.inventory b FULL JOIN held USING (store_id, product_id)
                              WHERE b.reserved IS DISTINCT FROM coalesce(held.units, 0)),
    'missingReservations', (SELECT count(*) FROM retailflow.order_items i
                            LEFT JOIN retailflow.stock_reservations r USING (order_id, store_id, product_id)
                            WHERE r.order_id IS NULL),
    'movementViolations', (SELECT count(*) FROM retailflow.inventory_movements
                           WHERE on_hand_before < 0 OR reserved_before < 0 OR reserved_before > on_hand_before
                              OR on_hand_after < 0 OR reserved_after < 0 OR reserved_after > on_hand_after),
    'orderTotalViolations', (SELECT count(*) FROM totals WHERE lines = 0 OR line_total <> total_amount),
    'sampleSha256', (SELECT encode(sha256(convert_to(rows::text, 'UTF8')), 'hex') FROM representative)
);
COMMIT;
