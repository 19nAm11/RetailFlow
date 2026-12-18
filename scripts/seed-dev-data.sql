\set ON_ERROR_STOP on
BEGIN;
SET LOCAL search_path = pg_catalog, pg_temp;

DO $guard$
DECLARE
    fixture_tables text;
BEGIN
    IF current_database() <> 'retailflow_demo'
        OR NOT EXISTS (
            SELECT 1 FROM pg_database WHERE datname = current_database()
                AND shobj_description(oid, 'pg_database') = 'RetailFlow disposable development demo v1'
        )
        OR (inet_server_addr() IS NOT NULL AND inet_server_addr() NOT IN ('127.0.0.1'::inet, '::1'::inet))
        OR (inet_client_addr() IS NOT NULL AND inet_client_addr() NOT IN ('127.0.0.1'::inet, '::1'::inet)) THEN
        RAISE EXCEPTION 'Demo seed requires the marked retailflow_demo database on a local connection';
    END IF;

    IF to_regclass('retailflow.__ef_migrations_history') IS NULL THEN
        RAISE EXCEPTION 'Apply the RetailFlow migrations before seeding';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM retailflow.__ef_migrations_history
        WHERE "MigrationId" = '20261208201010_HardenSchemaIntegrity') THEN
        RAISE EXCEPTION 'Apply the RetailFlow schema hardening migration before seeding';
    END IF;
    IF to_regclass('retailflow.order_events') IS NULL THEN
        RAISE EXCEPTION 'Apply the RetailFlow order event history migration before seeding';
    END IF;

    SELECT string_agg(format('%I.%I', schemaname, tablename), ', ' ORDER BY tablename) INTO fixture_tables
    FROM pg_tables WHERE schemaname = 'retailflow' AND tablename <> '__ef_migrations_history';
    EXECUTE 'LOCK TABLE ' || fixture_tables || ' IN SHARE ROW EXCLUSIVE MODE';
END;
$guard$;

SELECT EXISTS (
    SELECT 1 FROM retailflow.users
    WHERE id = md5('retailflow-demo-user:demo-admin')::uuid
        AND identity_issuer = 'https://retailflow-demo.invalid' AND identity_subject = 'demo-admin'
) AS demo_already_seeded \gset

\if :demo_already_seeded
    \echo RetailFlow demo data is already present. Existing rows were preserved.
\else

DO $empty_database$
DECLARE
    fixture_table text;
    has_rows boolean;
BEGIN
    FOR fixture_table IN SELECT tablename FROM pg_tables
        WHERE schemaname = 'retailflow' AND tablename <> '__ef_migrations_history'
    LOOP
        EXECUTE format('SELECT EXISTS (SELECT 1 FROM retailflow.%I)', fixture_table) INTO has_rows;
        IF has_rows THEN
            RAISE EXCEPTION 'First demo seed requires empty RetailFlow tables. Existing rows found in %', fixture_table;
        END IF;
    END LOOP;
END;
$empty_database$;

INSERT INTO retailflow.stores (id, code, name, city, region, country_code, is_active, created_at, updated_at)
SELECT md5('retailflow-demo-store:' || code)::uuid, code, name, city, 'FL', 'US', active,
    '2026-01-01 09:00:00+00', '2026-01-01 09:00:00+00'
FROM (VALUES
    ('DEMO-NORTH', 'Seabrook North', 'Tampa', true),
    ('DEMO-SOUTH', 'Seabrook South', 'Clearwater', true),
    ('DEMO-CLOSED', 'Seabrook Closed', 'St. Petersburg', false)
) AS stores(code, name, city, active);

INSERT INTO retailflow.products (id, sku, name, description, unit_price, currency, is_active, created_at, updated_at)
SELECT md5('retailflow-demo-product:' || sku)::uuid, sku, name, description, price, 'USD', true,
    '2026-01-01 09:00:00+00', '2026-01-01 09:00:00+00'
FROM (VALUES
    ('DEMO-MUG', 'Porcelain mug', 'Fictional catalog item', 12.50),
    ('DEMO-BOTTLE', 'Trail bottle', 'Fictional catalog item', 20.00),
    ('DEMO-BAG', 'Canvas tote', 'Fictional catalog item', 8.00)
) AS products(sku, name, description, price);

INSERT INTO retailflow.users (id, identity_issuer, identity_subject, is_admin, created_at, disabled_at)
SELECT md5('retailflow-demo-user:' || subject)::uuid, 'https://retailflow-demo.invalid', subject, is_admin,
    '2026-01-01 09:00:00+00', CASE WHEN disabled THEN timestamptz '2026-01-01 09:00:00+00' END
FROM (VALUES
    ('demo-admin', true, false), ('demo-manager', false, false), ('demo-associate', false, false),
    ('demo-viewer', false, false), ('demo-disabled', false, true)
) AS users(subject, is_admin, disabled);

INSERT INTO retailflow.store_memberships (user_id, store_id, role, granted_at, revoked_at)
SELECT u.id, s.id, grants.role, '2026-01-01 09:00:00+00',
    CASE WHEN grants.revoked THEN timestamptz '2026-01-01 09:30:00+00' END
FROM (VALUES
    ('demo-manager', 'DEMO-NORTH', 'manager', false),
    ('demo-manager', 'DEMO-SOUTH', 'manager', false),
    ('demo-manager', 'DEMO-CLOSED', 'manager', false),
    ('demo-associate', 'DEMO-SOUTH', 'associate', false),
    ('demo-viewer', 'DEMO-NORTH', 'viewer', false),
    ('demo-viewer', 'DEMO-SOUTH', 'viewer', true),
    ('demo-disabled', 'DEMO-NORTH', 'manager', false)
) AS grants(subject, code, role, revoked)
JOIN retailflow.users u ON u.identity_issuer = 'https://retailflow-demo.invalid' AND u.identity_subject = grants.subject
JOIN retailflow.stores s ON s.code = grants.code;

CREATE TEMP TABLE demo_balances ON COMMIT DROP AS
SELECT s.id AS store_id, p.id AS product_id, b.opening_quantity, b.reorder_threshold
FROM (VALUES
    ('DEMO-NORTH', 'DEMO-MUG', 20, 5), ('DEMO-NORTH', 'DEMO-BAG', 4, 6),
    ('DEMO-SOUTH', 'DEMO-BOTTLE', 10, 4), ('DEMO-SOUTH', 'DEMO-BAG', 0, 5)
) AS b(code, sku, opening_quantity, reorder_threshold)
JOIN retailflow.stores s ON s.code = b.code
JOIN retailflow.products p ON p.sku = b.sku;

CREATE TEMP TABLE demo_orders ON COMMIT DROP AS
SELECT md5('retailflow-demo-order:' || fixture.key)::uuid AS order_id, fixture.key,
    s.id AS store_id, p.id AS product_id, u.id AS actor_id, p.unit_price, b.opening_quantity,
    fixture.quantity, fixture.final_status, fixture.created_at, fixture.created_at + interval '3 minutes' AS closed_at
FROM (VALUES
    ('demo-confirmed', 'DEMO-NORTH', 'DEMO-MUG', 'demo-manager', 2, 'confirmed', timestamptz '2026-01-01 11:00:00+00'),
    ('demo-cancelled', 'DEMO-SOUTH', 'DEMO-BOTTLE', 'demo-associate', 3, 'cancelled', timestamptz '2026-01-01 11:10:00+00')
) AS fixture(key, code, sku, subject, quantity, final_status, created_at)
JOIN retailflow.stores s ON s.code = fixture.code
JOIN retailflow.products p ON p.sku = fixture.sku
JOIN retailflow.users u ON u.identity_issuer = 'https://retailflow-demo.invalid' AND u.identity_subject = fixture.subject
JOIN demo_balances b ON b.store_id = s.id AND b.product_id = p.id;

INSERT INTO retailflow.inventory (store_id, product_id, on_hand, reserved, reorder_threshold, updated_at)
SELECT b.store_id, b.product_id,
    b.opening_quantity - COALESCE(CASE WHEN o.final_status = 'confirmed' THEN o.quantity END, 0),
    0, b.reorder_threshold, COALESCE(o.closed_at, '2026-01-01 10:00:00+00')
FROM demo_balances b LEFT JOIN demo_orders o USING (store_id, product_id);

INSERT INTO retailflow.orders (id, store_id, created_by_user_id, status, currency, total_amount, created_at, expires_at)
SELECT order_id, store_id, actor_id, 'pending', 'USD', quantity * unit_price, created_at, created_at + interval '15 minutes'
FROM demo_orders;

INSERT INTO retailflow.order_items (order_id, store_id, product_id, quantity, unit_price)
SELECT order_id, store_id, product_id, quantity, unit_price FROM demo_orders;

INSERT INTO retailflow.stock_reservations (order_id, store_id, product_id)
SELECT order_id, store_id, product_id FROM demo_orders;

INSERT INTO retailflow.idempotency_records (actor_user_id, store_id, operation, idempotency_key, request_hash,
    status, response_status, order_id, created_at, completed_at)
SELECT actor_id, store_id, 'orders.create', key,
    sha256(convert_to('orders.create:v1' || chr(10) || replace(product_id::text, '-', '') || ':' || quantity || chr(10), 'UTF8')),
    'completed', 201, order_id, created_at, created_at
FROM demo_orders;

UPDATE retailflow.orders actual
SET status = fixture.final_status, closed_at = fixture.closed_at, closed_by_user_id = fixture.actor_id
FROM demo_orders fixture WHERE actual.id = fixture.order_id;

CREATE TEMP TABLE demo_movements ON COMMIT DROP AS
SELECT 'receipt:' || b.store_id || ':' || b.product_id AS fixture_key, b.store_id, b.product_id, NULL::uuid AS order_id,
    'inventory.adjusted' AS event_type, 'receipt' AS kind, md5('retailflow-demo-user:demo-manager')::uuid AS actor_id,
    timestamptz '2026-01-01 10:00:00+00' AS occurred_at, 'Fictional opening stock' AS reason,
    0 AS on_hand_before, b.opening_quantity AS on_hand_after, 0 AS reserved_before, 0 AS reserved_after
FROM demo_balances b WHERE b.opening_quantity > 0
UNION ALL
SELECT o.key || ':' || movement.kind, o.store_id, o.product_id, o.order_id, movement.event_type,
    movement.kind, o.actor_id, movement.occurred_at, NULL,
    o.opening_quantity, movement.on_hand_after, movement.reserved_before, movement.reserved_after
FROM demo_orders o CROSS JOIN LATERAL (VALUES
    ('order.created', 'reserve', o.created_at, o.opening_quantity, 0, o.quantity),
    ('order.' || o.final_status, CASE o.final_status WHEN 'confirmed' THEN 'confirm' ELSE 'release' END,
        o.closed_at, o.opening_quantity - CASE WHEN o.final_status = 'confirmed' THEN o.quantity ELSE 0 END, o.quantity, 0)
) AS movement(event_type, kind, occurred_at, on_hand_after, reserved_before, reserved_after);

-- The recorded publication is fixture history so a dispatcher has no demo work to send.
INSERT INTO retailflow.outbox_events (event_id, aggregate_id, store_id, order_id, event_type, schema_version, payload,
    occurred_at, dispatch_after_at, published_at, attempt_count)
SELECT md5('retailflow-demo-event:' || fixture_key)::uuid, COALESCE(order_id, store_id), store_id, order_id,
    event_type, 1, jsonb_build_object('fixture', true, 'productId', product_id, 'orderId', order_id),
    occurred_at, occurred_at, occurred_at, 1
FROM demo_movements;

INSERT INTO retailflow.inventory_movements (id, store_id, product_id, order_id, event_id, kind, actor_user_id,
    correlation_id, occurred_at, reason, on_hand_before, on_hand_after, reserved_before, reserved_after)
SELECT md5('retailflow-demo-movement:' || fixture_key)::uuid, store_id, product_id, order_id,
    md5('retailflow-demo-event:' || fixture_key)::uuid, kind, actor_id,
    md5('retailflow-demo-correlation:' || fixture_key)::uuid, occurred_at, reason,
    on_hand_before, on_hand_after, reserved_before, reserved_after
FROM demo_movements;

INSERT INTO retailflow.order_events (order_id, sequence, event_type, occurred_at, actor_user_id, correlation_id)
SELECT order_id, CASE WHEN kind = 'reserve' THEN 1 ELSE 2 END,
    CASE WHEN kind = 'reserve' THEN 'order.reserved' ELSE event_type END,
    occurred_at, actor_id, md5('retailflow-demo-correlation:' || fixture_key)::uuid
FROM demo_movements
WHERE order_id IS NOT NULL;

\endif

COMMIT;
