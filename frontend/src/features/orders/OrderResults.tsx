import { RetryButton } from '@/shared/ui/requestFeedback';
import { useInfiniteQuery, useQueryClient } from '@tanstack/react-query';
import { useRef, useState } from 'react';
import { Link } from 'react-router';
import type { Store } from '@/shared/api/client';
import type { OrderQuery } from '@/shared/api/contracts';
import { ApiError } from '@/shared/api/errors';
import { sessionApi } from '@/shared/auth/session';
import { usdAmount } from '@/shared/format/usd';
import { Button } from '@/shared/ui/controls';
import { DataTable } from '@/shared/ui/DataTable';
import { Notice } from '@/shared/ui/feedback';
import pageStyles from '@/shared/ui/page.module.css';
import { orderTimestamp } from './orderFormatting';
import { OrderStatusBadge } from './OrderStatusBadge';
import styles from './OrdersList.module.css';

export function OrderResults({
  filters,
  stores,
  search,
}: {
  filters: Omit<OrderQuery, 'limit' | 'cursor' | 'sort'>;
  stores: Store[];
  search: string;
}) {
  const client = useQueryClient();
  const pageStatus = useRef<HTMLSpanElement>(null);
  const [page, setPage] = useState(0);
  const queryKey = [
    'orders',
    'list',
    filters,
    stores.map((store) => store.id).sort(),
  ];
  const orders = useInfiniteQuery({
    queryKey,
    initialPageParam: null as string | null,
    queryFn: ({ pageParam, signal }) =>
      sessionApi
        .listOrders(
          {
            ...filters,
            sort: '-createdAt',
            limit: 25,
            cursor: pageParam ?? undefined,
          },
          { signal },
        )
        .then(({ data }) => data),
    getNextPageParam: (last) => last.nextCursor,
  });
  const rows = orders.data?.pages[page]?.items ?? [];
  const names = new Map(stores.map((store) => [store.id, store.name]));
  const issue = orders.error instanceof ApiError ? orders.error : undefined;
  const denied = issue?.status === 403 || issue?.status === 404;
  const staleCursor = issue?.code === 'invalid-cursor';
  const nextCached = Boolean(orders.data?.pages[page + 1]);

  function goToPage(index: number) {
    setPage(index);
    pageStatus.current?.focus({ preventScroll: true });
  }

  async function nextPage() {
    if (!nextCached) {
      const next = await orders.fetchNextPage();
      if (!next.data?.pages[page + 1]) return;
    }
    goToPage(page + 1);
  }

  if (orders.isPending)
    return (
      <p role="status" className={styles.state}>
        Loading orders…
      </p>
    );
  return (
    <>
      {!denied && rows.length > 0 && (
        <DataTable caption="Orders">
          <thead>
            <tr>
              <th scope="col">Order</th>
              {!filters.storeId && <th scope="col">Store</th>}
              <th scope="col">Status</th>
              <th scope="col">Created (UTC)</th>
              <th scope="col" data-align="end">
                Order total (USD)
              </th>
            </tr>
          </thead>
          <tbody>
            {rows.map((order) => (
              <tr key={order.id}>
                <th scope="row">
                  <Link
                    className={pageStyles.link}
                    title={order.id}
                    aria-label={`View order ${order.id}`}
                    to={{ pathname: `/app/orders/${order.id}`, search }}
                  >
                    #{order.id.slice(0, 8)}
                  </Link>
                </th>
                {!filters.storeId && (
                  <td>{names.get(order.storeId) ?? order.storeId}</td>
                )}
                <td>
                  <OrderStatusBadge status={order.status} />
                </td>
                <td className={styles.timestamp}>
                  <time dateTime={order.createdAt}>
                    {orderTimestamp.format(new Date(order.createdAt))}
                  </time>
                </td>
                <td data-align="end">
                  {usdAmount(BigInt(order.totalAmount.replace('.', '')))}
                </td>
              </tr>
            ))}
          </tbody>
        </DataTable>
      )}
      {orders.error && (
        <div className={styles.state}>
          <div role="alert">
            <Notice tone={denied ? 'warning' : 'danger'}>
              {denied
                ? 'You don’t have permission to view orders in this scope.'
                : staleCursor
                  ? 'This page has expired. Restart the order list.'
                  : orders.isFetchNextPageError
                    ? 'Could not load the next page of orders.'
                    : 'Could not load orders.'}
            </Notice>
          </div>
          {staleCursor ? (
            <div>
              <Button
                onClick={() => {
                  goToPage(0);
                  void client.resetQueries({ queryKey, exact: true });
                }}
              >
                Restart list
              </Button>
            </div>
          ) : (
            !denied &&
            !orders.isFetchNextPageError && (
              <div>
                <RetryButton onRetry={orders.refetch}>Try again</RetryButton>
              </div>
            )
          )}
        </div>
      )}
      {!orders.error && rows.length === 0 && (
        <div className={styles.state} role="status">
          <Notice tone="neutral">
            {page > 0
              ? 'No orders on this page.'
              : filters.status || filters.createdFrom || filters.createdBefore
                ? 'No orders match these filters.'
                : 'No orders have been recorded in this scope.'}
          </Notice>
        </div>
      )}
      {!denied && (rows.length > 0 || page > 0) && (
        <div
          className={styles.pagination}
          role="group"
          aria-label="Order pages"
        >
          <Button
            disabled={page === 0 || orders.isFetchingNextPage}
            onClick={() => goToPage(page - 1)}
          >
            Previous page
          </Button>
          <span ref={pageStatus} role="status" tabIndex={-1}>
            {orders.isFetchingNextPage
              ? 'Loading next page…'
              : `Page ${page + 1} · ${rows.length} ${rows.length === 1 ? 'order' : 'orders'}`}
          </span>
          <Button
            disabled={
              orders.isFetchingNextPage ||
              staleCursor ||
              (!nextCached && !orders.hasNextPage)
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
