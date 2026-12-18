import { RetryButton } from '@/shared/ui/requestFeedback';
import { useQuery } from '@tanstack/react-query';
import { ApiError } from '@/shared/api/errors';
import { sessionApi } from '@/shared/auth/session';
import { Notice } from '@/shared/ui/feedback';
import pageStyles from '@/shared/ui/page.module.css';
import { orderTimestamp } from './orderFormatting';
import styles from './OrdersList.module.css';

export const orderEventsKey = (id: string) => ['orders', 'events', id] as const;

const eventLabels = {
  'order.reserved': 'Stock reserved',
  'order.confirmed': 'Order confirmed',
  'order.cancelled': 'Order cancelled',
  'order.expired': 'Reservation expired',
} as const;

export function OrderEventHistory({ orderId }: { orderId: string }) {
  const history = useQuery({
    queryKey: orderEventsKey(orderId),
    queryFn: ({ signal }) =>
      sessionApi.getOrderEvents(orderId, { signal }).then(({ data }) => data),
  });
  const denied =
    history.error instanceof ApiError &&
    (history.error.status === 403 || history.error.status === 404);
  return (
    <section className={pageStyles.panel} aria-labelledby="order-history">
      <div className={styles.details}>
        <h2 id="order-history">Event history</h2>
        {history.isPending ? (
          <p role="status">Loading order events…</p>
        ) : history.isError ? (
          <>
            <div role="alert">
              <Notice tone={denied ? 'warning' : 'danger'}>
                {denied
                  ? 'Order event history is unavailable for this account.'
                  : 'Could not load order events.'}
              </Notice>
            </div>
            {!denied && (
              <div>
                <RetryButton onRetry={history.refetch}>
                  Retry event history
                </RetryButton>
              </div>
            )}
          </>
        ) : history.data.events.length === 0 ? (
          <Notice tone="neutral">No order events have been recorded.</Notice>
        ) : (
          <ol className={styles.timeline}>
            {history.data.events.map((event) => {
              const actor =
                event.actor.kind === 'user' && event.actor.userId
                  ? `User ID ${event.actor.userId}`
                  : event.actor.kind === 'worker' && event.actor.processName
                    ? `Process ${event.actor.processName}`
                    : undefined;
              return (
                <li key={event.sequence}>
                  <strong>{eventLabels[event.eventType]}</strong>
                  <span>
                    <time dateTime={event.occurredAt}>
                      {orderTimestamp.format(new Date(event.occurredAt))} UTC
                    </time>
                    {actor && ` · ${actor}`}
                  </span>
                </li>
              );
            })}
          </ol>
        )}
      </div>
    </section>
  );
}
