import { RetryButton } from '@/shared/ui/requestFeedback';
import { useInfiniteQuery, useQueryClient } from '@tanstack/react-query';
import { useRef, useState } from 'react';
import type { InventoryMovement, MovementQuery } from '@/shared/api/contracts';
import { ApiError } from '@/shared/api/errors';
import { sessionApi } from '@/shared/auth/session';
import { Button } from '@/shared/ui/controls';
import { DataTable } from '@/shared/ui/DataTable';
import { Notice } from '@/shared/ui/feedback';
import { movementLabels } from './movementHistoryFilters';
import styles from './MovementHistoryPage.module.css';

const timestamp = new Intl.DateTimeFormat('en-US', {
  dateStyle: 'medium',
  timeStyle: 'medium',
  timeZone: 'UTC',
});
const delta = new Intl.NumberFormat('en-US', { signDisplay: 'exceptZero' });

function MovementTable({ movements }: { movements: InventoryMovement[] }) {
  return (
    <DataTable caption="Inventory movements">
      <thead>
        <tr>
          <th scope="col">Timestamp (UTC)</th>
          <th scope="col">Product SKU</th>
          <th scope="col">Movement type</th>
          <th scope="col" data-align="end">
            On-hand delta
          </th>
          <th scope="col" data-align="end">
            Reserved delta
          </th>
          <th scope="col">Reason</th>
          <th scope="col">Actor or process</th>
        </tr>
      </thead>
      <tbody>
        {movements.map((item) => {
          const date = new Date(item.occurredAt);
          return (
            <tr key={item.id}>
              <td className={styles.timestamp}>
                <time dateTime={item.occurredAt} title={item.occurredAt}>
                  {Number.isFinite(date.valueOf())
                    ? timestamp.format(date)
                    : item.occurredAt}
                </time>
              </td>
              <th scope="row">{item.sku}</th>
              <td>{movementLabels[item.kind]}</td>
              <td data-align="end">{delta.format(item.onHandDelta)}</td>
              <td data-align="end">{delta.format(item.reservedDelta)}</td>
              <td className={styles.reason}>
                {item.reason || item.reasonCode || '—'}
              </td>
              <td className={styles.actor}>
                {item.actor.kind === 'user' && item.actor.userId ? (
                  <>
                    <span>User ID</span>
                    <code>{item.actor.userId}</code>
                  </>
                ) : item.actor.kind === 'worker' && item.actor.name ? (
                  <>
                    <span>Process</span>
                    {item.actor.name}
                  </>
                ) : (
                  '—'
                )}
              </td>
            </tr>
          );
        })}
      </tbody>
    </DataTable>
  );
}

export function MovementResults({
  actorId,
  filters,
}: {
  actorId: string;
  filters: Omit<MovementQuery, 'cursor' | 'limit' | 'sort'>;
}) {
  const client = useQueryClient();
  const [page, setPage] = useState(0);
  const pageStatus = useRef<HTMLSpanElement>(null);
  const queryKey = ['inventory', 'movements', actorId, filters];
  const history = useInfiniteQuery({
    queryKey,
    queryFn: ({ pageParam, signal }) =>
      sessionApi
        .listInventoryMovements(
          {
            ...filters,
            limit: 25,
            sort: '-occurredAt',
            cursor: pageParam ?? undefined,
          },
          { signal },
        )
        .then(({ data }) => data),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.nextCursor,
  });
  const rows = history.data?.pages[page]?.items ?? [];
  const status =
    history.error instanceof ApiError ? history.error.status : undefined;
  const denied = status === 403 || status === 404;
  const invalidCursor =
    history.error instanceof ApiError &&
    history.error.code === 'invalid-cursor';
  const nextCached = !!history.data?.pages[page + 1];

  function goToPage(index: number) {
    setPage(index);
    pageStatus.current?.focus({ preventScroll: true });
  }

  async function nextPage() {
    if (nextCached) {
      goToPage(page + 1);
      return;
    }
    const next = await history.fetchNextPage();
    if (next.data?.pages[page + 1]) goToPage(page + 1);
  }

  function restart() {
    goToPage(0);
    void client.resetQueries({ queryKey, exact: true });
  }

  if (history.isPending)
    return (
      <p role="status" className={styles.state}>
        Loading movement history…
      </p>
    );

  return (
    <>
      {!denied && rows.length > 0 && <MovementTable movements={rows} />}
      {history.error && (
        <div className={styles.state}>
          <div role="alert">
            <Notice tone={denied ? 'warning' : 'danger'}>
              {denied
                ? 'You don’t have permission to view movement history for this store.'
                : invalidCursor
                  ? 'This page link has expired. Restart the movement history.'
                  : history.isFetchNextPageError
                    ? 'Could not load the next page of movements.'
                    : history.error.message}
            </Notice>
          </div>
          {invalidCursor && (
            <div>
              <Button onClick={restart}>Restart history</Button>
            </div>
          )}
          {!denied && !invalidCursor && !history.isFetchNextPageError && (
            <div>
              <RetryButton onRetry={history.refetch}>Try again</RetryButton>
            </div>
          )}
        </div>
      )}
      {!history.error && rows.length === 0 && (
        <div className={styles.state} role="status">
          <Notice tone="neutral">
            {filters.productId ||
            filters.kind ||
            filters.occurredFrom ||
            filters.occurredBefore
              ? 'No movements match these filters.'
              : 'No inventory movements have been recorded for this store.'}
          </Notice>
        </div>
      )}
      {!denied && (rows.length > 0 || page > 0) && (
        <div
          className={styles.pageControls}
          role="group"
          aria-label="Movement pages"
        >
          <Button
            disabled={page === 0 || history.isFetchingNextPage}
            onClick={() => goToPage(page - 1)}
          >
            Previous page
          </Button>
          <span ref={pageStatus} role="status" tabIndex={-1}>
            {history.isFetchingNextPage
              ? 'Loading next page…'
              : `Page ${page + 1} · ${rows.length} ${rows.length === 1 ? 'movement' : 'movements'}`}
          </span>
          <Button
            disabled={
              history.isFetchingNextPage ||
              invalidCursor ||
              (!nextCached && !history.hasNextPage)
            }
            onClick={() => void nextPage()}
          >
            Next page
          </Button>
        </div>
      )}
    </>
  );
}
