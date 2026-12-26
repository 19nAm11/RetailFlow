BEGIN READ ONLY;

SELECT current_database() AS database_name, current_user AS observer;

SELECT e.event_type, e.event_id, e.published_at, e.quarantined_at,
       a.processed_at AS audit_processed_at,
       s.processed_at AS analytics_processed_at
FROM retailflow.outbox_events AS e
LEFT JOIN retailflow.processed_messages AS a
  ON a.event_id = e.event_id AND a.consumer_name = 'retailflow.audit'
LEFT JOIN retailflow.processed_messages AS s
  ON s.event_id = e.event_id AND s.consumer_name = 'retailflow.analytics.orders'
WHERE e.order_id = :'order_id'::uuid
ORDER BY e.event_type;

COMMIT;
