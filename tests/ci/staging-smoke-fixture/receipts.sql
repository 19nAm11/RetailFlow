\getenv fixture_password POSTGRES_PASSWORD
CREATE ROLE retailflow_smoke LOGIN PASSWORD :'fixture_password';
CREATE SCHEMA retailflow;

CREATE TABLE retailflow.outbox_events (
    event_id uuid PRIMARY KEY, store_id uuid NOT NULL, order_id uuid, event_type text NOT NULL,
    published_at timestamptz, quarantined_at timestamptz
);
CREATE TABLE retailflow.processed_messages (
    event_id uuid NOT NULL, consumer_name text NOT NULL, PRIMARY KEY (event_id, consumer_name)
);
CREATE TABLE retailflow.inventory_movements (
    id uuid PRIMARY KEY, store_id uuid NOT NULL, event_id uuid NOT NULL
);

INSERT INTO retailflow.outbox_events (event_id, store_id, order_id, event_type, published_at)
SELECT e::uuid, 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa', o::uuid, t, now()
FROM (VALUES
    ('40000000-0000-0000-0000-000000000001', '11111111-1111-1111-1111-111111111111', 'order.reserved'),
    ('40000000-0000-0000-0000-000000000002', '11111111-1111-1111-1111-111111111111', 'order.cancelled'),
    ('40000000-0000-0000-0000-000000000003', '22222222-2222-2222-2222-222222222222', 'order.reserved'),
    ('40000000-0000-0000-0000-000000000004', '22222222-2222-2222-2222-222222222222', 'order.confirmed'),
    ('40000000-0000-0000-0000-000000000005', NULL, 'inventory.adjusted')
) AS ids(e, o, t);
INSERT INTO retailflow.processed_messages SELECT event_id, 'retailflow.audit' FROM retailflow.outbox_events;
INSERT INTO retailflow.processed_messages SELECT event_id, 'retailflow.analytics.orders' FROM retailflow.outbox_events WHERE order_id IS NOT NULL;
INSERT INTO retailflow.inventory_movements VALUES
    ('33333333-3333-3333-3333-333333333333', 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa', '40000000-0000-0000-0000-000000000005');

GRANT CONNECT ON DATABASE retailflow TO retailflow_smoke;
GRANT USAGE ON SCHEMA retailflow TO retailflow_smoke;
GRANT SELECT (order_id, event_id, event_type, store_id, published_at, quarantined_at)
    ON retailflow.outbox_events TO retailflow_smoke;
GRANT SELECT (event_id, consumer_name) ON retailflow.processed_messages TO retailflow_smoke;
GRANT SELECT (id, store_id, event_id) ON retailflow.inventory_movements TO retailflow_smoke;
