import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useRef } from 'react';
import { Link, useLocation, useParams } from 'react-router';
import { storeDetailKey } from '@/features/stores/storeQueries';
import type { Order } from '@/shared/api/client';
import { ApiError } from '@/shared/api/errors';
import { invalidateAffectedReads } from '@/shared/api/queryInvalidation';
import { isResourceId } from '@/shared/api/resourceId';
import { sessionApi, useSession } from '@/shared/auth/session';
import { usdAmount } from '@/shared/format/usd';
import { Button } from '@/shared/ui/controls';
import { DataTable } from '@/shared/ui/DataTable';
import { Notice } from '@/shared/ui/feedback';
import { ReadError } from '@/shared/ui/requestFeedback';
import { PageHeading } from '@/shared/ui/PageHeading';
import pageStyles from '@/shared/ui/page.module.css';
import { OrderActions } from './OrderActions';
import { OrderEventHistory, orderEventsKey } from './OrderEventHistory';
import { orderTimestamp } from './orderFormatting';
import { canWriteOrders } from './orderPermissions';
import { OrderStatusBadge } from './OrderStatusBadge';
import styles from './OrdersList.module.css';

function UtcTime({ value }: { value: string }) {
  return <time dateTime={value}>{orderTimestamp.format(new Date(value))}</time>;
}

export function OrderDetailsPage() {
  const { orderId: routeOrderId = '' } = useParams();
  const orderId = routeOrderId.toLowerCase();
  const { search } = useLocation();
  const session = useSession();
  const client = useQueryClient();
  const summaryHeading = useRef<HTMLHeadingElement>(null);
  const validId = isResourceId(orderId);
  const detailKey = ['orders', 'details', orderId];
  const detail = useQuery({
    queryKey: detailKey,
    enabled: session.kind === 'authenticated' && validId,
    queryFn: ({ signal }) =>
      sessionApi.getOrderById(orderId, { signal }).then(({ data }) => data),
  });
  const order = detail.data;
  const status =
    detail.error instanceof ApiError ? detail.error.status : undefined;
  const unavailable = !validId || status === 403 || status === 404;
  const storeId = order?.storeId ?? '';
  const store = useQuery({
    queryKey: storeDetailKey(storeId),
    enabled:
      session.kind === 'authenticated' && Boolean(storeId) && !unavailable,
    queryFn: ({ signal }) =>
      sessionApi.getStore(storeId, { signal }).then(({ data }) => data),
  });
  const canWrite =
    session.kind === 'authenticated' &&
    !detail.isError &&
    !detail.isFetching &&
    !store.isError &&
    !!store.data &&
    canWriteOrders(session.account, store.data);

  async function refreshHistory() {
    const queryKey = orderEventsKey(orderId);
    await client.cancelQueries({ queryKey, exact: true });
    await client.invalidateQueries({ queryKey, exact: true });
  }

  function refresh() {
    return Promise.all([detail.refetch(), refreshHistory()]);
  }

  function invalidateOrderDependents() {
    void invalidateAffectedReads(client, 'order');
  }

  async function refreshAfterActionFailure() {
    invalidateOrderDependents();
    void refreshHistory();
    const updated = await detail.refetch();
    return updated.isSuccess ? updated.data : undefined;
  }

  function orderCommitted(next: Order) {
    client.setQueryData(detailKey, next);
    void refreshHistory();
    invalidateOrderDependents();
  }

  return (
    <>
      <PageHeading
        title="Order details"
        description={
          order && !unavailable
            ? `Order #${order.id.slice(0, 8)}`
            : 'Review the recorded order and item prices.'
        }
      >
        <Link
          className={pageStyles.link}
          to={{ pathname: '/app/orders', search }}
        >
          Back to Orders
        </Link>
      </PageHeading>
      {session.kind !== 'authenticated' ? (
        <Notice tone="neutral">Sign in to view order details.</Notice>
      ) : unavailable ? (
        <div role="alert">
          <Notice tone="warning">
            {status === 403
              ? 'You don’t have permission to view this order.'
              : 'This order could not be found or is outside your store access.'}
          </Notice>
        </div>
      ) : detail.isPending ? (
        <p role="status">Loading order details…</p>
      ) : detail.isError && !order ? (
        <ReadError
          error={detail.error}
          message="Could not load this order."
          onRetry={detail.refetch}
        />
      ) : (
        order && (
          <div className={styles.detailPage}>
            <section
              className={pageStyles.panel}
              aria-labelledby="order-detail-summary"
            >
              <div className={styles.details}>
                <div className={styles.summaryHeading}>
                  <h2
                    id="order-detail-summary"
                    ref={summaryHeading}
                    tabIndex={-1}
                  >
                    Order summary
                  </h2>
                  <Button
                    disabled={detail.isFetching}
                    onClick={() => void refresh()}
                  >
                    {detail.isFetching ? 'Refreshing…' : 'Refresh order'}
                  </Button>
                </div>
                {detail.isError && (
                  <div role="alert">
                    <Notice tone="warning">
                      Could not refresh this order. Showing the last loaded
                      details.
                    </Notice>
                  </div>
                )}
                <dl className={styles.summary}>
                  <div>
                    <dt>Order ID</dt>
                    <dd>{order.id}</dd>
                  </div>
                  <div>
                    <dt>Store</dt>
                    <dd>
                      {store.data && !store.isError
                        ? `${store.data.name} · ${store.data.code}`
                        : storeId}
                    </dd>
                  </div>
                  <div>
                    <dt>Status</dt>
                    <dd>
                      <OrderStatusBadge status={order.status} />
                    </dd>
                  </div>
                  <div>
                    <dt>Total (USD)</dt>
                    <dd>
                      {usdAmount(BigInt(order.totalAmount.replace('.', '')))}
                    </dd>
                  </div>
                  <div>
                    <dt>Created (UTC)</dt>
                    <dd>
                      <UtcTime value={order.createdAt} />
                    </dd>
                  </div>
                  <div>
                    <dt>Reservation deadline (UTC)</dt>
                    <dd>
                      <UtcTime value={order.expiresAt} />
                    </dd>
                  </div>
                  {order.closedAt && (
                    <div>
                      <dt>Closed (UTC)</dt>
                      <dd>
                        <UtcTime value={order.closedAt} />
                      </dd>
                    </div>
                  )}
                </dl>
                <OrderActions
                  key={order.id}
                  order={order}
                  canWrite={canWrite}
                  onCommitted={orderCommitted}
                  onRefresh={refreshAfterActionFailure}
                  focusSummary={() => summaryHeading.current?.focus()}
                />
              </div>
              <DataTable caption="Order items">
                <thead>
                  <tr>
                    <th scope="col">SKU</th>
                    <th scope="col" data-align="end">
                      Quantity
                    </th>
                    <th scope="col" data-align="end">
                      Unit price at order (USD)
                    </th>
                    <th scope="col" data-align="end">
                      Line total (USD)
                    </th>
                  </tr>
                </thead>
                <tbody>
                  {order.items.map((item) => (
                    <tr key={item.productId}>
                      <th scope="row">{item.sku}</th>
                      <td data-align="end">
                        {item.quantity.toLocaleString('en-US')}
                      </td>
                      <td data-align="end">
                        {usdAmount(BigInt(item.unitPrice.replace('.', '')))}
                      </td>
                      <td data-align="end">
                        {usdAmount(BigInt(item.lineTotal.replace('.', '')))}
                      </td>
                    </tr>
                  ))}
                </tbody>
              </DataTable>
            </section>
            <OrderEventHistory orderId={order.id} />
          </div>
        )
      )}
    </>
  );
}
