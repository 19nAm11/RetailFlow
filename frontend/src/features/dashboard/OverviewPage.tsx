import { ReadError } from '@/shared/ui/requestFeedback';
import { usdAmount } from '@/shared/format/usd';
import { useAccessibleStores } from '@/features/stores/useAccessibleStores';
import { useQuery } from '@tanstack/react-query';
import {
  CalendarDays,
  Package,
  RefreshCw,
  ShoppingBag,
  Wallet,
} from 'lucide-react';
import { useState } from 'react';
import type { ReactNode } from 'react';
import type { Store } from '@/shared/api/client';
import { OrderStatusBadge } from '@/features/orders/OrderStatusBadge';
import { sessionApi, useSession } from '@/shared/auth/session';
import { Button, SelectField } from '@/shared/ui/controls';
import { DataTable } from '@/shared/ui/DataTable';
import { Notice } from '@/shared/ui/feedback';
import { PageHeading } from '@/shared/ui/PageHeading';
import { Dashboard } from './Dashboard';
import { loadOperations, loadSales, salesBounds } from './liveData';
import styles from './dashboard.module.css';

const utcDateTime = new Intl.DateTimeFormat('en-US', {
  timeZone: 'UTC',
  month: 'short',
  day: 'numeric',
  year: 'numeric',
  hour: '2-digit',
  minute: '2-digit',
  second: '2-digit',
  hourCycle: 'h23',
});

type DashboardRead<T> = {
  data: T | undefined;
  dataUpdatedAt: number;
  isError: boolean;
  error: unknown;
  refetch: () => Promise<unknown>;
};

function Read<T>({
  query,
  label,
  children,
}: {
  query: DashboardRead<T>;
  label: string;
  children: (data: T, updatedAt: number) => ReactNode;
}) {
  if (query.isError) {
    return (
      <div className={styles.readState}>
        <ReadError
          error={query.error}
          message={`Couldn’t load ${label}.`}
          deniedMessage={`Access to ${label} has changed. Choose a store or refresh access.`}
          onRetry={query.refetch}
          retryLabel={`Retry ${label}`}
        />
      </div>
    );
  }
  if (query.data === undefined)
    return (
      <p role="status" className={styles.readState}>
        Loading {label}…
      </p>
    );
  return children(query.data, query.dataUpdatedAt);
}

function Updated({ at }: { at: number }) {
  return (
    <p className={styles.freshness}>
      Loaded{' '}
      <time dateTime={new Date(at).toISOString()}>
        {utcDateTime.format(at)} UTC
      </time>
    </p>
  );
}

function Metric({
  title,
  description,
  value,
  icon,
  color,
  loadedAt,
}: {
  title: string;
  description: string;
  value: string;
  icon: ReactNode;
  color: number;
  loadedAt: number;
}) {
  return (
    <article className={styles.metric}>
      <div className={styles.metricHead}>
        <span className={styles.metricIcon} data-color={color}>
          {icon}
        </span>
        <h2>{title}</h2>
      </div>
      <strong>{value}</strong>
      <p>{description}</p>
      <Updated at={loadedAt} />
    </article>
  );
}

function DashboardReports({
  stores,
  allStores,
  refreshDirectory,
}: {
  stores: Store[];
  allStores: boolean;
  refreshDirectory: () => Promise<unknown>;
}) {
  const [days, setDays] = useState(7);
  const [anchor, setAnchor] = useState(() => new Date().toISOString());
  const storeIds = stores.map((store) => store.id);
  const sales = useQuery({
    queryKey: ['dashboard', 'sales', storeIds, anchor, days],
    queryFn: ({ signal }) => loadSales(storeIds, anchor, days, signal),
    gcTime: 0,
  });
  const operations = useQuery({
    queryKey: ['dashboard', 'operations', storeIds, anchor],
    queryFn: ({ signal }) => loadOperations(storeIds, signal),
    gcTime: 0,
  });
  const recent = useQuery({
    queryKey: ['dashboard', 'recent', storeIds, anchor],
    queryFn: ({ signal }) =>
      sessionApi.listOrders(
        {
          storeId: allStores ? undefined : stores[0]?.id,
          sort: '-createdAt',
          limit: 6,
        },
        { signal },
      ),
    gcTime: 0,
  });
  const names = new Map(stores.map((store) => [store.id, store.name]));
  const bounds = salesBounds(anchor, days);

  return (
    <>
      <PageHeading
        title="Dashboard overview"
        description={
          allStores
            ? `All stores you can access · ${stores.length} ${stores.length === 1 ? 'store' : 'stores'}`
            : `${stores[0]?.name} · ${stores[0]?.code}`
        }
      >
        <div className={styles.pageActions}>
          <SelectField
            label="Reporting period"
            hideLabel
            icon={<CalendarDays size={16} />}
            value={days}
            onChange={(event) =>
              setDays(event.currentTarget.value === '30' ? 30 : 7)
            }
          >
            <option value="7">Last 7 UTC days</option>
            <option value="30">Last 30 UTC days</option>
          </SelectField>
          <Button
            onClick={() => {
              void refreshDirectory();
              setAnchor(new Date().toISOString());
            }}
          >
            <RefreshCw size={17} aria-hidden="true" /> Refresh
          </Button>
        </div>
      </PageHeading>
      <p className={styles.dateRange}>
        Confirmation window{' '}
        <time dateTime={bounds.from}>
          {utcDateTime.format(new Date(bounds.from))}
        </time>
        {' to '}
        <time dateTime={bounds.to}>
          {utcDateTime.format(new Date(bounds.to))}
        </time>{' '}
        UTC
        <span>Start included, end excluded</span>
      </p>
      <div className={styles.liveMetrics}>
        <section
          aria-label="Confirmed sales and orders"
          className={styles.salesMetrics}
        >
          <Read query={sales} label="confirmed sales and orders">
            {({ cents, orders }, updatedAt) => (
              <>
                <Metric
                  title="Confirmed sales"
                  description={
                    orders === 0n
                      ? 'No sales confirmed in this window.'
                      : 'Sales confirmed in the selected window.'
                  }
                  value={usdAmount(cents)}
                  icon={<Wallet size={18} aria-hidden="true" />}
                  color={0}
                  loadedAt={updatedAt}
                />
                <Metric
                  title="Confirmed orders"
                  description="Orders confirmed in the selected window."
                  value={orders.toLocaleString('en-US')}
                  icon={<ShoppingBag size={18} aria-hidden="true" />}
                  color={1}
                  loadedAt={updatedAt}
                />
              </>
            )}
          </Read>
        </section>
        <section aria-label="Current reservations" className={styles.opsMetric}>
          <Read query={operations} label="current inventory and reservations">
            {({ activeReservations }, updatedAt) => (
              <Metric
                title="Active reservations"
                description="Orders still holding stock, including overdue holds awaiting release."
                value={activeReservations.toLocaleString('en-US')}
                icon={<Package size={18} aria-hidden="true" />}
                color={2}
                loadedAt={updatedAt}
              />
            )}
          </Read>
        </section>
      </div>
      <div className={styles.livePanels}>
        <section
          className={styles.panel}
          aria-labelledby="dashboard-stock-title"
        >
          <div className={styles.panelHeader}>
            <div>
              <h2 id="dashboard-stock-title">Low-stock products</h2>
              <p>Available stock at or below the store’s reorder threshold.</p>
            </div>
          </div>
          {operations.isError ? (
            <p className={styles.readState}>
              Couldn’t load low-stock products. Retry the operations read above.
            </p>
          ) : (
            <Read query={operations} label="low-stock products">
              {({ lowStock, hasMoreLowStock }, updatedAt) => (
                <>
                  {lowStock.length === 0 ? (
                    <p className={styles.readState}>
                      No low-stock products in this scope.
                    </p>
                  ) : (
                    <DataTable caption="Low-stock products">
                      <thead>
                        <tr>
                          <th scope="col">Product</th>
                          {allStores && <th scope="col">Store</th>}
                          <th scope="col" data-align="end">
                            Available
                          </th>
                          <th scope="col" data-align="end">
                            Threshold
                          </th>
                        </tr>
                      </thead>
                      <tbody>
                        {lowStock.map((row) => (
                          <tr key={`${row.storeId}-${row.productId}`}>
                            <th scope="row">
                              {row.name}
                              <small className={styles.secondaryRow}>
                                {row.sku}
                              </small>
                            </th>
                            {allStores && (
                              <td>{names.get(row.storeId) ?? 'Store'}</td>
                            )}
                            <td data-align="end">{row.available}</td>
                            <td data-align="end">{row.reorderThreshold}</td>
                          </tr>
                        ))}
                      </tbody>
                    </DataTable>
                  )}
                  <div className={styles.tableFooter}>
                    {hasMoreLowStock && (
                      <p>
                        Showing the six balances with the largest shortfalls.
                      </p>
                    )}
                    <Updated at={updatedAt} />
                  </div>
                </>
              )}
            </Read>
          )}
        </section>
        <section
          className={styles.panel}
          aria-labelledby="dashboard-orders-title"
        >
          <div className={styles.panelHeader}>
            <div>
              <h2 id="dashboard-orders-title">Recent order activity</h2>
              <p>
                Latest created orders and their current status, across all
                dates.
              </p>
            </div>
          </div>
          <Read query={recent} label="recent orders">
            {({ data }, updatedAt) => (
              <>
                {data.items.length === 0 ? (
                  <p className={styles.readState}>
                    No recent orders in this scope.
                  </p>
                ) : (
                  <DataTable caption="Recent orders">
                    <thead>
                      <tr>
                        <th scope="col">Order</th>
                        {allStores && <th scope="col">Store</th>}
                        <th scope="col">Status</th>
                        <th scope="col">Created (UTC)</th>
                      </tr>
                    </thead>
                    <tbody>
                      {data.items.map((order) => (
                        <tr key={order.id}>
                          <th scope="row" title={order.id}>
                            #{order.id.slice(0, 8)}
                          </th>
                          {allStores && (
                            <td>
                              {names.get(order.storeId) ??
                                `Store ${order.storeId.slice(0, 8)}`}
                            </td>
                          )}
                          <td>
                            <OrderStatusBadge status={order.status} />
                          </td>
                          <td>
                            <time dateTime={order.createdAt}>
                              {utcDateTime.format(new Date(order.createdAt))}
                            </time>
                          </td>
                        </tr>
                      ))}
                    </tbody>
                  </DataTable>
                )}
                <div className={styles.tableFooter}>
                  <Updated at={updatedAt} />
                </div>
              </>
            )}
          </Read>
        </section>
      </div>
      <p className={styles.dashboardSource}>
        Reads use committed orders and inventory. Load times can differ by
        panel.
      </p>
    </>
  );
}

function LiveOverview() {
  const { directory, selectedId, selectedStore, selectStore } =
    useAccessibleStores(true);
  if (
    !directory.isError &&
    directory.data?.length &&
    (selectedId === 'all' || selectedStore)
  ) {
    return (
      <DashboardReports
        stores={selectedStore ? [selectedStore] : directory.data}
        allStores={selectedId === 'all'}
        refreshDirectory={directory.refetch}
      />
    );
  }
  return (
    <>
      <PageHeading
        title="Dashboard overview"
        description="View committed sales and current operations for your stores."
      />
      <Read query={directory} label="your stores">
        {(stores) =>
          stores.length === 0 ? (
            <Notice>No stores are available for this account.</Notice>
          ) : (
            <div className={styles.readState}>
              <Notice tone="warning">
                This store is unavailable. Select a store you can access.
              </Notice>
              <Button onClick={() => selectStore('all')}>
                Show all accessible stores
              </Button>
            </div>
          )
        }
      </Read>
    </>
  );
}

export function OverviewPage() {
  return useSession().kind === 'demo' ? <Dashboard /> : <LiveOverview />;
}
