-- Execute only inside a fresh, migrated test container, in one transaction.
DO $guard$
BEGIN
    IF current_database() <> 'retailflow_e2e' OR EXISTS (SELECT FROM retailflow.stores)
       OR EXISTS (SELECT FROM retailflow.products) OR EXISTS (SELECT FROM retailflow.users) THEN
        RAISE EXCEPTION 'Expected an empty disposable database';
    END IF;
END;
$guard$;

INSERT INTO retailflow.users (id,identity_issuer,identity_subject,is_admin,created_at)
VALUES ('40000000-0000-4000-8000-000000000001', @issuer, @subject, false, '2026-01-01T00:00Z');

INSERT INTO retailflow.stores (id,code,name,city,region,country_code,is_active,created_at,updated_at)
SELECT ('10000000-0000-4000-8000-' || lpad(n::text,12,'0'))::uuid, 'K6-' || n, 'Test shop ' || n,
       'Tampa','FL','US',true,'2026-01-01T00:00Z','2026-01-01T00:00Z'
FROM generate_series(1,10) AS n;

INSERT INTO retailflow.store_memberships (user_id,store_id,role,granted_at)
SELECT u.id,s.id,'associate','2026-01-01T00:00Z' FROM retailflow.users u CROSS JOIN retailflow.stores s;

INSERT INTO retailflow.products (id,sku,name,unit_price,currency,is_active,created_at,updated_at)
SELECT ('20000000-0000-4000-8000-' || lpad(n::text,12,'0'))::uuid, 'SKU-' || lpad(n::text,4,'0'),
       'Test item ' || n, (500 + n)::numeric / 100, 'USD',true,'2026-01-01T00:00Z','2026-01-01T00:00Z'
FROM generate_series(1,1000) AS n;

INSERT INTO retailflow.inventory (store_id,product_id,on_hand,reserved,reorder_threshold,updated_at)
SELECT s.id,p.id,1000,0,20,'2026-01-03T00:00Z' FROM retailflow.stores s CROSS JOIN retailflow.products p;

-- One closed historical order per store/SKU. This is list history, not a replay of worker activity.
CREATE TEMP TABLE history ON COMMIT DROP AS
SELECT ('30000000-0000-4000-8000-' || lpad(n::text,12,'0'))::uuid AS id, store_id, product_id,
       timestamptz '2026-01-02T00:00Z' + n * interval '1 second' AS opened,
       CASE WHEN n % 5 = 0 THEN 'cancelled' ELSE 'confirmed' END AS outcome
FROM (SELECT store_id,product_id,row_number() OVER (ORDER BY store_id,product_id) n FROM retailflow.inventory) b;

INSERT INTO retailflow.orders (id,store_id,created_by_user_id,status,currency,total_amount,created_at,expires_at)
SELECT h.id,h.store_id,u.id,'pending','USD',p.unit_price,h.opened,h.opened + interval '15 minutes'
FROM history h JOIN retailflow.products p ON p.id=h.product_id CROSS JOIN retailflow.users u;

INSERT INTO retailflow.order_items (order_id,store_id,product_id,quantity,unit_price)
SELECT h.id,h.store_id,h.product_id,1,p.unit_price FROM history h JOIN retailflow.products p ON p.id=h.product_id;
INSERT INTO retailflow.stock_reservations (order_id,store_id,product_id)
SELECT id,store_id,product_id FROM history;
UPDATE retailflow.orders o SET status=h.outcome,closed_at=h.opened + interval '1 minute',closed_by_user_id=o.created_by_user_id
FROM history h WHERE o.id=h.id;
INSERT INTO retailflow.order_events (order_id,sequence,event_type,occurred_at,actor_user_id,correlation_id)
SELECT id,1,'order.reserved',created_at,created_by_user_id,id FROM retailflow.orders
UNION ALL
SELECT id,2,'order.' || status,closed_at,closed_by_user_id,id FROM retailflow.orders;
ANALYZE retailflow.orders;
ANALYZE retailflow.inventory;
ANALYZE retailflow.products;
