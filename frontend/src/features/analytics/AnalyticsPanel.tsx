import type { ReactNode } from 'react';
import { ReadError } from '@/shared/ui/requestFeedback';
import pageStyles from '@/shared/ui/page.module.css';
import styles from './AnalyticsPage.module.css';

const timestamp = new Intl.DateTimeFormat('en-US', {
  dateStyle: 'medium',
  timeStyle: 'medium',
  timeZone: 'UTC',
});

export function AnalyticsPanel<T>({
  id,
  title,
  description,
  query,
  children,
}: {
  id: string;
  title: string;
  description: string;
  query: {
    data?: T;
    dataUpdatedAt: number;
    error: unknown;
    isPending: boolean;
    isFetching: boolean;
    refetch: () => Promise<unknown>;
  };
  children: (data: T) => ReactNode;
}) {
  return (
    <section
      className={`${pageStyles.panel} ${styles.panel}`}
      aria-labelledby={id}
    >
      <header className={styles.panelHeader}>
        <div>
          <h2 id={id}>{title}</h2>
          <p className={styles.details}>{description}</p>
        </div>
        {query.dataUpdatedAt > 0 && !query.error && (
          <span className={styles.freshness}>
            {query.isFetching ? (
              'Refreshing…'
            ) : (
              <>
                Loaded{' '}
                <time dateTime={new Date(query.dataUpdatedAt).toISOString()}>
                  {timestamp.format(new Date(query.dataUpdatedAt))} UTC
                </time>
              </>
            )}
          </span>
        )}
      </header>
      <div className={styles.panelBody}>
        {query.isPending ? (
          <p role="status">Loading {title.toLowerCase()}…</p>
        ) : query.error ? (
          <ReadError
            error={query.error}
            message={`Could not load ${title.toLowerCase()}.`}
            deniedMessage="You don’t have access to analytics for this store selection."
            retryLabel={`Retry ${title.toLowerCase()}`}
            onRetry={query.refetch}
            disabled={query.isFetching}
          />
        ) : (
          query.data !== undefined && children(query.data)
        )}
      </div>
    </section>
  );
}
