import { ReadError } from '@/shared/ui/requestFeedback';
import { useQuery } from '@tanstack/react-query';
import { Link } from 'react-router';
import { sessionApi } from '@/shared/auth/session';
import pageStyles from '@/shared/ui/page.module.css';
import type { AdjustmentTarget } from './adjustmentValidation';
import styles from './InventoryAdjustment.module.css';

const timestamp = new Intl.DateTimeFormat('en-US', {
  dateStyle: 'short',
  timeStyle: 'medium',
  timeZone: 'UTC',
});

export function RecentAdjustmentMovements({
  storeId,
  productId,
}: AdjustmentTarget) {
  const history = useQuery({
    queryKey: ['inventory', 'adjustment-recovery', storeId, productId],
    queryFn: ({ signal }) =>
      sessionApi
        .listInventoryMovements(
          { storeId, productId, sort: '-occurredAt', limit: 5 },
          { signal },
        )
        .then(({ data }) => data),
  });
  if (history.isPending) return <p role="status">Loading recent movements…</p>;
  if (history.isError)
    return (
      <div className={styles.stage}>
        <ReadError
          error={history.error}
          message="Could not load recent movements."
          onRetry={history.refetch}
          retryLabel="Retry movement lookup"
        />
      </div>
    );

  return (
    <div role="status">
      <strong>Recent movements (UTC)</strong>
      {history.data.items.length ? (
        <ul className={styles.movements}>
          {history.data.items.map((item) => (
            <li key={item.id}>
              <time dateTime={item.occurredAt}>
                {timestamp.format(new Date(item.occurredAt))}
              </time>
              {' · '}
              {item.kind}
              {' · On hand: '}
              {item.before.onHand}
              {' → '}
              {item.after.onHand}
              {item.reason && ` · ${item.reason}`}
            </li>
          ))}
        </ul>
      ) : (
        <p>No recent movements were returned.</p>
      )}
      <Link
        className={pageStyles.link}
        to={`/app/inventory/movements?${new URLSearchParams({ store: storeId, product: productId })}`}
      >
        Open full movement history
      </Link>
    </div>
  );
}
