import { ReadError } from '@/shared/ui/requestFeedback';
import {
  useInfiniteQuery,
  useQuery,
  useQueryClient,
} from '@tanstack/react-query';
import { useRef, useState } from 'react';
import { useSearchParams } from 'react-router';
import { Dashboard } from '@/features/dashboard/Dashboard';
import { useAccessibleStores } from '@/features/stores/useAccessibleStores';
import type { DashboardOperations, Store } from '@/shared/api/client';
import { ApiError } from '@/shared/api/errors';
import { sessionApi, useSession } from '@/shared/auth/session';
import { usdAmount } from '@/shared/format/usd';
import { Button, TextInput } from '@/shared/ui/controls';
import { DataTable } from '@/shared/ui/DataTable';
import { Notice } from '@/shared/ui/feedback';
import { PageHeading } from '@/shared/ui/PageHeading';
import pageStyles from '@/shared/ui/page.module.css';
import { ConfirmedSalesChart, DailyOrdersChart } from './AnalyticsCharts';
import { AnalyticsPanel } from './AnalyticsPanel';
import { cents, defaultReportDates, readReportWindow } from './reportWindow';
import styles from './AnalyticsPage.module.css';

const display = new Intl.NumberFormat('en-US');
type StockRow = DashboardOperations['lowStock'][number];

function StockTable({ rows, stores }: { rows: StockRow[]; stores?: Store[] }) {
  if (!rows.length)
    return (
      <Notice tone="neutral">
        No products are at or below their reorder threshold.
      </Notice>
    );
  const storeNames = new Map(stores?.map((store) => [store.id, store.name]));
  return (
    <DataTable caption="Low-stock balances">
      <thead>
        <tr>
          <th scope="col">Product</th>
          <th scope="col">SKU</th>
          {stores && <th scope="col">Store</th>}
          <th scope="col" data-align="end">
            On hand
          </th>
          <th scope="col" data-align="end">
            Reserved
          </th>
          <th scope="col" data-align="end">
            Available
          </th>
          <th scope="col" data-align="end">
            Reorder threshold
          </th>
        </tr>
      </thead>
      <tbody>
        {rows.map((row) => (
          <tr key={`${row.storeId}:${row.productId}`}>
            <th scope="row">{row.name}</th>
            <td>{row.sku}</td>
            {stores && <td>{storeNames.get(row.storeId) ?? row.storeId}</td>}
            <td data-align="end">{display.format(row.onHand)}</td>
            <td data-align="end">{display.format(row.reserved)}</td>
            <td data-align="end">
              <strong>{display.format(row.available)}</strong>
            </td>
            <td data-align="end">{display.format(row.reorderThreshold)}</td>
          </tr>
        ))}
      </tbody>
    </DataTable>
  );
}

const stockDescription =
  'Current availability after reservations. Date filters apply to sales and orders.';

function StoreLowStock({ storeId }: { storeId: string }) {
  const client = useQueryClient();
  const key = ['analytics', 'low-stock', storeId];
  const stock = useInfiniteQuery({
    queryKey: key,
    queryFn: ({ signal, pageParam }) =>
      sessionApi
        .listLowStock(
          {
            storeId,
            limit: 25,
            cursor: pageParam ?? undefined,
          },
          { signal },
        )
        .then(({ data }) => data),
    initialPageParam: null as string | null,
    getNextPageParam: (page) => page.nextCursor,
  });
  const expiredCursor =
    stock.error instanceof ApiError && stock.error.code === 'invalid-cursor';
  return (
    <AnalyticsPanel
      id="report-stock"
      title="Low stock"
      description={stockDescription}
      query={
        stock.isFetchNextPageError &&
        !(
          stock.error instanceof ApiError &&
          (stock.error.status === 403 || stock.error.status === 404)
        )
          ? { ...stock, error: null }
          : stock
      }
    >
      {({ pages }) => (
        <>
          <StockTable
            rows={[
              ...new Map(
                pages
                  .flatMap((page) => page.items)
                  .map((item) => [item.productId, item]),
              ).values(),
            ]}
          />
          {stock.isFetchNextPageError && (
            <div role="alert">
              <Notice tone="warning">
                {expiredCursor
                  ? 'The inventory cursor expired. Restart the list.'
                  : 'Could not load more balances.'}
              </Notice>
            </div>
          )}
          {stock.hasNextPage && (
            <Button
              disabled={stock.isFetchingNextPage}
              onClick={() =>
                void (expiredCursor
                  ? client.resetQueries({ queryKey: key, exact: true })
                  : stock.fetchNextPage())
              }
            >
              {expiredCursor
                ? 'Restart low-stock list'
                : stock.isFetchingNextPage
                  ? 'Loading more…'
                  : 'Load more low-stock balances'}
            </Button>
          )}
        </>
      )}
    </AnalyticsPanel>
  );
}

function NetworkLowStock({
  stores,
  storeIds,
}: {
  stores: Store[];
  storeIds: string[];
}) {
  const stock = useQuery({
    queryKey: ['analytics', 'low-stock', storeIds],
    queryFn: ({ signal }) =>
      sessionApi
        .getDashboardOperations(storeIds, { signal })
        .then(({ data }) => data),
  });
  return (
    <AnalyticsPanel
      id="report-stock"
      title="Low stock"
      description={stockDescription}
      query={stock}
    >
      {({ lowStock, hasMoreLowStock }) => (
        <>
          <StockTable rows={lowStock} stores={stores} />
          {hasMoreLowStock && (
            <p className={styles.details}>
              Showing the six most urgent balances. Choose a store to view its
              full low-stock list.
            </p>
          )}
        </>
      )}
    </AnalyticsPanel>
  );
}

function DateReports({
  storeIds,
  window,
}: {
  storeIds: string[];
  window: Extract<ReturnType<typeof readReportWindow>, { dates: unknown }>;
}) {
  const ranges = window.dates;
  const dailyRequest = { storeIds, ...ranges, includeEmpty: true };
  const sales = useQuery({
    queryKey: ['analytics', 'daily-sales', storeIds, ranges],
    queryFn: ({ signal }) =>
      sessionApi
        .getDailySales(dailyRequest, { signal })
        .then(({ data }) => data),
  });
  const orders = useQuery({
    queryKey: ['analytics', 'daily-orders', storeIds, ranges],
    queryFn: ({ signal }) =>
      sessionApi
        .getDailyOrders(dailyRequest, { signal })
        .then(({ data }) => data),
  });
  const top = useQuery({
    queryKey: ['analytics', 'top-products', storeIds, ranges],
    queryFn: ({ signal }) =>
      sessionApi
        .getTopProducts(
          { storeIds, ...window.timestamps, limit: 10 },
          { signal },
        )
        .then(({ data }) => data),
  });

  return (
    <>
      <div className={styles.chartGrid}>
        <AnalyticsPanel
          id="report-sales"
          title="Confirmed sales"
          description="Sales by UTC confirmation date."
          query={sales}
        >
          {(days) => <ConfirmedSalesChart days={days} />}
        </AnalyticsPanel>
        <AnalyticsPanel
          id="report-orders"
          title="Daily orders"
          description="Orders by UTC creation date and current status."
          query={orders}
        >
          {(days) => <DailyOrdersChart days={days} />}
        </AnalyticsPanel>
      </div>
      <AnalyticsPanel
        id="report-products"
        title="Top products"
        description="Up to 10 products ranked by confirmed units sold in the period."
        query={top}
      >
        {(products) =>
          products.length ? (
            <DataTable caption="Top products by units sold">
              <thead>
                <tr>
                  <th scope="col">Product</th>
                  <th scope="col">SKU</th>
                  <th scope="col" data-align="end">
                    Units sold
                  </th>
                  <th scope="col" data-align="end">
                    Confirmed sales (USD)
                  </th>
                </tr>
              </thead>
              <tbody>
                {products.map((product) => (
                  <tr key={product.productId}>
                    <th scope="row">{product.name}</th>
                    <td>{product.sku}</td>
                    <td data-align="end">
                      {display.format(product.unitsSold)}
                    </td>
                    <td data-align="end">
                      {usdAmount(cents(product.completedSalesUsd))}
                    </td>
                  </tr>
                ))}
              </tbody>
            </DataTable>
          ) : (
            <Notice tone="neutral">
              No product sales were confirmed in this period.
            </Notice>
          )
        }
      </AnalyticsPanel>
    </>
  );
}

function DateFilters({
  from,
  through,
  apply,
}: {
  from: string;
  through: string;
  apply: (from: string, through: string) => void;
}) {
  const [error, setError] = useState<string>();
  return (
    <form
      className={styles.filters}
      noValidate
      onSubmit={(event) => {
        event.preventDefault();
        const fields = new FormData(event.currentTarget);
        const start = String(fields.get('from') ?? '');
        const end = String(fields.get('through') ?? '');
        const bounds = readReportWindow(start, end);
        if ('error' in bounds) {
          setError(bounds.error);
          return;
        }
        setError(undefined);
        apply(start, end);
      }}
    >
      <TextInput
        label="From date (UTC)"
        type="date"
        name="from"
        defaultValue={from}
        required
      />
      <TextInput
        label="Through date (UTC)"
        type="date"
        name="through"
        defaultValue={through}
        required
      />
      <Button variant="primary" type="submit">
        Apply dates
      </Button>
      {error && <p role="alert">{error}</p>}
    </form>
  );
}

function LiveAnalytics() {
  const client = useQueryClient();
  const { directory, selectedId, selectedStore } = useAccessibleStores(true);
  const [params, setParams] = useSearchParams();
  const [defaults] = useState(() => defaultReportDates(new Date()));
  const heading = useRef<HTMLHeadingElement>(null);
  const from = params.get('from') ?? defaults.from;
  const through = params.get('through') ?? defaults.through;
  const window = readReportWindow(from, through);
  const stores =
    selectedId === 'all'
      ? (directory.data ?? [])
      : selectedStore
        ? [selectedStore]
        : [];
  const storeIds = stores.map((store) => store.id).sort();
  const canReport =
    !directory.isError && storeIds.length > 0 && storeIds.length <= 100;

  function apply(start: string, end: string) {
    const next = new URLSearchParams(params);
    next.set('from', start);
    next.set('through', end);
    heading.current?.focus({ preventScroll: true });
    setParams(next, { preventScrollReset: true });
  }

  return (
    <>
      <PageHeading
        title="Analytics"
        description={
          selectedStore
            ? `Review sales, orders, and stock for ${selectedStore.name}.`
            : 'Review sales, orders, and stock across accessible stores.'
        }
      >
        <Button
          disabled={!canReport}
          onClick={async () => {
            const updated = await directory.refetch();
            if (updated.isSuccess)
              void client.invalidateQueries({ queryKey: ['analytics'] });
          }}
        >
          Refresh reports
        </Button>
      </PageHeading>
      <div className={styles.page}>
        <section
          className={`${pageStyles.panel} ${pageStyles.panelHeader} ${styles.header}`}
          aria-labelledby="reporting-period"
        >
          <h2 id="reporting-period" ref={heading} tabIndex={-1}>
            Reporting period
          </h2>
          <DateFilters
            key={JSON.stringify([from, through])}
            from={from}
            through={through}
            apply={apply}
          />
          <p className={styles.details}>
            Dates include the full selected UTC days. Reports read committed
            data. Each timestamp shows when its report was loaded.
          </p>
        </section>
        {directory.isPending ? (
          <p role="status">Loading stores…</p>
        ) : directory.isError ? (
          <ReadError
            error={directory.error}
            message="Could not load stores for analytics."
            deniedMessage="You don’t have permission to load stores for analytics."
            onRetry={directory.refetch}
            retryLabel="Retry stores"
          />
        ) : selectedId !== 'all' && !selectedStore ? (
          <div role="alert">
            <Notice tone="warning">
              This store is unavailable. Choose a store you can access.
            </Notice>
          </div>
        ) : stores.length === 0 ? (
          <Notice tone="neutral">
            No stores are available for this account.
          </Notice>
        ) : stores.length > 100 ? (
          <Notice tone="neutral">
            Choose a store. An analytics request supports up to 100 stores.
          </Notice>
        ) : (
          <>
            {'error' in window ? (
              <div role="alert">
                <Notice tone="warning">{window.error}</Notice>
              </div>
            ) : (
              <DateReports storeIds={storeIds} window={window} />
            )}
            {selectedStore ? (
              <StoreLowStock storeId={selectedStore.id} />
            ) : (
              <NetworkLowStock stores={stores} storeIds={storeIds} />
            )}
          </>
        )}
      </div>
    </>
  );
}

export function AnalyticsPage() {
  return useSession().kind === 'authenticated' ? (
    <LiveAnalytics />
  ) : (
    <Dashboard analytics />
  );
}
