import { RetryButton } from '@/shared/ui/requestFeedback';
import { useInfiniteQuery, useQueryClient } from '@tanstack/react-query';
import { useState } from 'react';
import { ApiError } from '@/shared/api/errors';
import { sessionApi } from '@/shared/auth/session';
import { Button, SelectField, TextInput } from '@/shared/ui/controls';
import { Notice } from '@/shared/ui/feedback';
import styles from './InventoryAdjustment.module.css';

export type InventoryProduct = {
  id: string;
  sku: string;
  name: string;
  unitPrice: string;
};

export function InventoryProductPicker({
  storeId,
  onSelect,
  confirmLabel = 'Continue',
  activeOnly = false,
}: {
  storeId: string;
  onSelect: (product: InventoryProduct) => void;
  confirmLabel?: string;
  activeOnly?: boolean;
}) {
  const [search, setSearch] = useState('');
  const client = useQueryClient();
  const key = ['inventory-product-picker', storeId, search, activeOnly];
  const products = useInfiniteQuery({
    queryKey: key,
    initialPageParam: null as string | null,
    queryFn: ({ signal, pageParam }) =>
      sessionApi
        .listProducts(
          storeId,
          {
            search: search || undefined,
            isActive: activeOnly || undefined,
            limit: 25,
            cursor: pageParam ?? undefined,
          },
          { signal },
        )
        .then(({ data }) => data),
    getNextPageParam: (page) => page.nextCursor,
  });
  const rows = [
    ...new Map(
      products.data?.pages
        .flatMap((page) => page.items)
        .map((item) => [item.id, item]),
    ).values(),
  ];
  const forbidden =
    products.error instanceof ApiError &&
    (products.error.status === 403 || products.error.status === 404);
  const invalidCursor =
    products.error instanceof ApiError &&
    products.error.code === 'invalid-cursor';
  const [selectedId, setSelectedId] = useState('');
  const selected = rows.find((row) => row.id === selectedId);

  return (
    <div className={styles.stage}>
      <form
        className={styles.search}
        key={search}
        onSubmit={(event) => {
          event.preventDefault();
          setSelectedId('');
          setSearch(
            String(
              new FormData(event.currentTarget).get('search') ?? '',
            ).trim(),
          );
        }}
      >
        <TextInput
          label="Search products"
          name="search"
          type="search"
          maxLength={200}
          defaultValue={search}
          placeholder="Product name or SKU"
        />
        <Button type="submit">Search</Button>
      </form>
      {products.isPending && <p role="status">Loading products…</p>}
      {products.error && (
        <div role="alert">
          <Notice tone={forbidden ? 'warning' : 'danger'}>
            {products.error.message}
          </Notice>
        </div>
      )}
      {products.isError && !products.isFetchNextPageError && !forbidden && (
        <RetryButton onRetry={products.refetch}>
          Retry product search
        </RetryButton>
      )}
      {!products.isPending && !products.isError && rows.length === 0 && (
        <div role="status">
          <Notice tone="neutral">No catalog products match this search.</Notice>
        </div>
      )}
      {!forbidden && rows.length > 0 && (
        <>
          <SelectField
            label="Product"
            value={selectedId}
            onChange={(event) => setSelectedId(event.currentTarget.value)}
          >
            <option value="">Select a product</option>
            {rows.map((row) => (
              <option key={row.id} value={row.id}>
                {row.sku} · {row.name}
              </option>
            ))}
          </SelectField>
          <div className={styles.actions}>
            {products.hasNextPage && (
              <Button
                disabled={products.isFetchingNextPage}
                onClick={() => {
                  if (invalidCursor)
                    void client.resetQueries({ queryKey: key, exact: true });
                  else void products.fetchNextPage();
                }}
              >
                {invalidCursor
                  ? 'Restart product list'
                  : products.isFetchingNextPage
                    ? 'Loading more…'
                    : 'Load more products'}
              </Button>
            )}
            <Button
              variant="primary"
              disabled={
                !selected ||
                products.isError ||
                (products.isFetching && !products.isFetchingNextPage)
              }
              onClick={() => {
                if (selected) onSelect(selected);
              }}
            >
              {confirmLabel}
            </Button>
          </div>
        </>
      )}
    </div>
  );
}
