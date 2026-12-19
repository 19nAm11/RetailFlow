import { ReadError } from '@/shared/ui/requestFeedback';
import { invalidateAffectedReads } from '@/shared/api/queryInvalidation';
import {
  skipToken,
  useInfiniteQuery,
  useQueryClient,
} from '@tanstack/react-query';
import { Search } from 'lucide-react';
import { useRef } from 'react';
import { Link, useSearchParams } from 'react-router';
import {
  scopedPath,
  storeName,
  useStoreScope,
} from '@/features/stores/storeScope';
import { useAccessibleStores } from '@/features/stores/useAccessibleStores';
import type {
  InventoryListItem,
  InventoryMovement,
} from '@/shared/api/contracts';
import { ApiError } from '@/shared/api/errors';
import { sessionApi, useSession } from '@/shared/auth/session';
import { Button, TextInput } from '@/shared/ui/controls';
import { DataTable } from '@/shared/ui/DataTable';
import { Badge, Notice } from '@/shared/ui/feedback';
import { useToast } from '@/shared/ui/useToast';
import { PageHeading } from '@/shared/ui/PageHeading';
import pageStyles from '@/shared/ui/page.module.css';
import { getDemoInventory } from './demoInventory';
import { InventoryAdjustment } from './InventoryAdjustment';
import {
  canAuditInventory,
  hasInventoryAuditAccess,
} from './inventoryAuditAccess';
import styles from './InventoryPage.module.css';

type Balance = Pick<
  InventoryListItem,
  | 'storeId'
  | 'productId'
  | 'sku'
  | 'name'
  | 'onHand'
  | 'reserved'
  | 'available'
  | 'reorderThreshold'
  | 'isLowStock'
> & {
  storeName?: string;
};

const quantity = new Intl.NumberFormat('en-US');

function InventoryTable({ rows, demo }: { rows: Balance[]; demo: boolean }) {
  return (
    <DataTable caption="Inventory balances">
      <thead>
        <tr>
          <th scope="col">Product</th>
          <th scope="col">SKU</th>
          {demo && <th scope="col">Store</th>}
          <th scope="col" data-align="end">
            On hand (physical)
          </th>
          <th scope="col" data-align="end">
            Reserved
          </th>
          <th scope="col" data-align="end" className={styles.available}>
            Available
          </th>
          <th scope="col" data-align="end">
            Reorder threshold
          </th>
          <th scope="col">Stock status</th>
        </tr>
      </thead>
      <tbody>
        {rows.map((row) => (
          <tr key={`${row.storeId}:${row.productId}`}>
            <th scope="row">{row.name}</th>
            <td>{row.sku}</td>
            {demo && <td>{row.storeName}</td>}
            <td data-align="end">{quantity.format(row.onHand)}</td>
            <td data-align="end">{quantity.format(row.reserved)}</td>
            <td data-align="end" className={styles.available}>
              {quantity.format(row.available)}
            </td>
            <td data-align="end">{quantity.format(row.reorderThreshold)}</td>
            <td>
              <Badge tone={row.isLowStock ? 'warning' : 'success'}>
                {row.isLowStock ? 'Low stock' : 'Above threshold'}
              </Badge>
            </td>
          </tr>
        ))}
      </tbody>
    </DataTable>
  );
}

export function InventoryPage() {
  const session = useSession();
  const live = session.kind === 'authenticated';
  const demo = session.kind === 'demo';
  const { scope } = useStoreScope();
  const { directory, selectedId, selectedStore } = useAccessibleStores(live);
  const [params, setParams] = useSearchParams();
  const heading = useRef<HTMLHeadingElement>(null);
  const toast = useToast();
  const client = useQueryClient();
  const term = params.get('search')?.trim() ?? '';
  const storeId = live && !directory.isError ? selectedStore?.id : undefined;
  const key = [
    'inventory',
    'balances',
    live ? session.account.id : null,
    storeId,
    term,
  ];
  const balances = useInfiniteQuery({
    queryKey: key,
    initialPageParam: null as string | null,
    queryFn: storeId
      ? ({ signal, pageParam }) =>
          sessionApi
            .listInventory(
              storeId,
              {
                limit: 25,
                search: term || undefined,
                cursor: pageParam ?? undefined,
              },
              { signal },
            )
            .then(({ data }) => data)
      : skipToken,
    getNextPageParam: (last) => last.nextCursor,
  });

  const rows = demo
    ? getDemoInventory(scope, term)
    : [
        ...new Map(
          balances.data?.pages
            .flatMap((page) => page.items)
            .map((balance) => [balance.productId, balance]),
        ).values(),
      ];
  const loading =
    live && (directory.isPending || (!!storeId && balances.isPending));
  const error = directory.isError ? directory.error : balances.error;
  const denied =
    error instanceof ApiError && (error.status === 403 || error.status === 404);
  const invalidCursor =
    error instanceof ApiError && error.code === 'invalid-cursor';
  const showTable = rows.length > 0 && !denied;
  const canAdjust =
    live &&
    !denied &&
    selectedStore?.isActive &&
    !!storeId &&
    session.account.memberships.some(
      (grant) =>
        grant.storeId === storeId &&
        grant.permissions.includes('inventoryWrite'),
    );

  function focusInventory() {
    heading.current?.focus({ preventScroll: true });
  }

  function adjustmentSaved(movement: InventoryMovement) {
    const result =
      movement.kind === 'receipt'
        ? 'Stock receipt saved.'
        : 'Stock correction saved.';
    toast({
      text: `${result} ${movement.sku} now has ${quantity.format(movement.after.onHand)} on hand and ${quantity.format(movement.after.available)} available.`,
    });
    void invalidateAffectedReads(client, 'inventory');
  }

  function search(value: string) {
    const next = new URLSearchParams(params);
    if (value) next.set('search', value);
    else next.delete('search');
    focusInventory();
    setParams(next, { preventScrollReset: true });
  }

  return (
    <>
      <PageHeading
        title="Inventory"
        description={
          demo
            ? `Stock balances for ${storeName(scope)}.`
            : storeId && selectedStore
              ? `Stock balances for ${selectedStore.name}.`
              : 'View inventory for a store you can access.'
        }
      >
        <div className={styles.headingActions}>
          {live && hasInventoryAuditAccess(session.account) && (
            <Link
              className={pageStyles.link}
              to={scopedPath(
                '/app/inventory/movements',
                selectedStore &&
                  canAuditInventory(session.account, selectedStore)
                  ? selectedStore.id
                  : 'all',
              )}
            >
              Movement history
            </Link>
          )}
          {canAdjust && selectedStore && storeId && (
            <InventoryAdjustment
              key={storeId}
              storeId={storeId}
              storeName={selectedStore.name}
              onSaved={adjustmentSaved}
              focusInventory={focusInventory}
            />
          )}
        </div>
      </PageHeading>
      <section
        className={pageStyles.panel}
        aria-labelledby="inventory-balances"
      >
        <div className={`${pageStyles.panelHeader} ${styles.header}`}>
          <h2 id="inventory-balances" ref={heading} tabIndex={-1}>
            Inventory balances
          </h2>
          <p className={styles.definition}>
            On hand is the physical stock recorded for the store. Reserved units
            are held for orders. Available stock is on hand minus reserved. A
            balance is low on stock when available units are at or below its
            reorder threshold.
          </p>
          {(demo || storeId) && (
            <form
              key={term}
              className={styles.search}
              onSubmit={(event) => {
                event.preventDefault();
                const data = new FormData(event.currentTarget);
                search(String(data.get('search') ?? '').trim());
              }}
            >
              <TextInput
                label="Search inventory"
                name="search"
                type="search"
                defaultValue={term}
                maxLength={200}
                placeholder="Search product name or SKU…"
                icon={<Search size={17} />}
              />
              <Button type="submit" variant="primary">
                Search
              </Button>
              {term && <Button onClick={() => search('')}>Clear search</Button>}
            </form>
          )}
        </div>
        {showTable && <InventoryTable rows={rows} demo={demo} />}
        <div className={styles.status}>
          <div role="status">
            {loading &&
              (directory.isPending ? 'Loading stores…' : 'Loading inventory…')}
            {!loading && !error && !storeId && !demo && (
              <Notice tone={selectedId === 'all' ? 'neutral' : 'warning'}>
                {!directory.data?.length
                  ? 'No stores are available for this account.'
                  : selectedId === 'all'
                    ? 'Select a store to view its inventory.'
                    : 'This store is unavailable. Select a store you can access.'}
              </Notice>
            )}
            {!loading && !error && (storeId || demo) && rows.length === 0 && (
              <Notice tone="neutral">
                {term
                  ? 'No inventory balances match your search.'
                  : 'This store has no recorded inventory balances.'}
              </Notice>
            )}
            {showTable &&
              `${rows.length} ${rows.length === 1 ? 'balance' : 'balances'} shown`}
            {balances.isFetchingNextPage && ' · Loading more balances…'}
          </div>
          {error && (
            <ReadError
              error={error}
              deniedMessage="You don’t have access to this inventory. Select a store you can access."
              message={
                directory.isError
                  ? 'Could not load your stores.'
                  : invalidCursor
                    ? 'This page of results has expired. Restart the list.'
                    : balances.isFetchNextPageError
                      ? 'More inventory balances could not be loaded.'
                      : error instanceof ApiError && error.errors?.search?.[0]
                        ? error.errors.search[0]
                        : 'Could not load inventory.'
              }
              onRetry={
                balances.isFetchNextPageError
                  ? undefined
                  : directory.isError
                    ? directory.refetch
                    : balances.refetch
              }
            />
          )}
          {showTable && balances.hasNextPage && (
            <Button
              disabled={balances.isFetchingNextPage}
              onClick={() => {
                if (invalidCursor) {
                  void client.resetQueries({ queryKey: key, exact: true });
                } else {
                  void balances.fetchNextPage();
                }
              }}
            >
              {invalidCursor ? 'Restart list' : 'Load more balances'}
            </Button>
          )}
        </div>
      </section>
    </>
  );
}
