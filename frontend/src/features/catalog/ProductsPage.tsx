import { ReadError } from '@/shared/ui/requestFeedback';
import { useInfiniteQuery, useQueryClient } from '@tanstack/react-query';
import { Search } from 'lucide-react';
import { useRef } from 'react';
import { useSearchParams } from 'react-router';
import { useAccessibleStores } from '@/features/stores/useAccessibleStores';
import { ApiError } from '@/shared/api/client';
import { invalidateAffectedReads } from '@/shared/api/queryInvalidation';
import type {
  ProductDetails,
  ProductQuery,
  ProductSort,
} from '@/shared/api/contracts';
import { sessionApi, useSession } from '@/shared/auth/session';
import { usdAmount } from '@/shared/format/usd';
import { Button, SelectField, TextInput } from '@/shared/ui/controls';
import { DataTable } from '@/shared/ui/DataTable';
import { Badge, Notice } from '@/shared/ui/feedback';
import { useToast } from '@/shared/ui/useToast';
import { PageHeading } from '@/shared/ui/PageHeading';
import pageStyles from '@/shared/ui/page.module.css';
import {
  ProductDeactivate,
  ProductEditor,
  productDetailKey,
} from './ProductActions';
import { products } from './products';
import actionStyles from './productActions.module.css';
import styles from './ProductsPage.module.css';

const sortOptions = {
  sku: 'SKU (A–Z)',
  '-sku': 'SKU (Z–A)',
  name: 'Name (A–Z)',
  '-name': 'Name (Z–A)',
} satisfies Record<ProductSort, string>;

function readSort(value: string | null): ProductSort {
  return value === '-sku' || value === 'name' || value === '-name'
    ? value
    : 'sku';
}

function sampleMatches(
  search: string,
  isActive: boolean | undefined,
  sort: ProductSort,
) {
  const term = search.toLowerCase();
  const field = sort === 'name' || sort === '-name' ? 'name' : 'sku';
  const direction = sort.startsWith('-') ? -1 : 1;
  return products
    .filter(
      (product) =>
        (isActive === undefined || isActive === product.isActive) &&
        [product.sku, product.name].some((value) =>
          value.toLowerCase().includes(term),
        ),
    )
    .sort((a, b) => direction * a[field].localeCompare(b[field]))
    .map((product) => ({
      ...product,
      id: product.sku,
      unitPrice: product.price,
    }));
}

export function ProductsPage() {
  const session = useSession();
  const live = session.kind === 'authenticated';
  const admin = live && session.account.isAdmin;
  const needsStore = live && !admin;
  const [params, setParams] = useSearchParams();
  const queryClient = useQueryClient();
  const heading = useRef<HTMLHeadingElement>(null);
  const toast = useToast();
  const { directory, selectedId, selectedStore, selectStore } =
    useAccessibleStores(needsStore);
  const store = selectedId === 'all' ? directory.data?.[0] : selectedStore;
  const term = params.get('search')?.trim() ?? '';
  const statusParam = params.get('status');
  const status =
    statusParam === 'active' || statusParam === 'inactive' ? statusParam : '';
  const isActive = status ? status === 'active' : undefined;
  const sort = readSort(params.get('sort'));
  const canLoad = live && (admin || (!!store && !directory.isError));
  const queryKey = [
    'catalog',
    session.kind === 'authenticated' ? session.account.id : null,
    admin ? 'admin' : store?.id,
    term,
    status,
    sort,
  ];

  const catalog = useInfiniteQuery({
    queryKey,
    enabled: canLoad,
    initialPageParam: null as string | null,
    queryFn: async ({ pageParam, signal }) => {
      const query: ProductQuery = {
        search: term || undefined,
        isActive,
        sort,
        limit: 25,
        cursor: pageParam ?? undefined,
      };
      const response =
        store && !admin
          ? await sessionApi.listProducts(store.id, query, { signal })
          : await sessionApi.listAdminProducts(query, { signal });
      return response.data;
    },
    getNextPageParam: (last) => last.nextCursor,
  });

  const rows = live
    ? [
        ...new Map(
          catalog.data?.pages
            .flatMap((page) => page.items)
            .map((product) => [product.id, product]),
        ).values(),
      ]
    : sampleMatches(term, isActive, sort);
  const accessError =
    needsStore && directory.isError ? directory.error : catalog.error;
  const denied =
    accessError instanceof ApiError &&
    (accessError.status === 403 || accessError.status === 404);
  const loading =
    (needsStore && directory.isPending) || (canLoad && catalog.isPending);
  const showTable =
    loading || (rows.length > 0 && (!live || canLoad) && !denied);
  const canManage = admin && !denied;
  const columns = canManage ? [1, 2, 3, 4, 5] : [1, 2, 3, 4];

  function focusCatalog() {
    heading.current?.focus({ preventScroll: true });
  }

  function productSaved(
    product: ProductDetails,
    action: 'created' | 'updated' | 'deactivated',
  ) {
    toast({ text: `${product.name} was ${action}.` });
    queryClient.setQueryData(productDetailKey(product.id), product);
    void invalidateAffectedReads(queryClient, 'product');
  }

  function applyFilters(search: string, nextStatus: string, nextSort: string) {
    const next = new URLSearchParams(params);
    for (const [key, value] of Object.entries({
      search,
      status: nextStatus,
      sort: nextSort === 'sku' ? '' : nextSort,
    })) {
      if (value) next.set(key, value);
      else next.delete(key);
    }
    focusCatalog();
    setParams(next, { preventScrollReset: true });
  }

  return (
    <>
      <PageHeading
        title="Products"
        description="Browse the shared product catalog."
      >
        {canManage && (
          <ProductEditor onSaved={productSaved} focusCatalog={focusCatalog} />
        )}
      </PageHeading>
      <section className={pageStyles.panel} aria-labelledby="product-directory">
        <div className={`${pageStyles.panelHeader} ${styles.header}`}>
          <h2 ref={heading} tabIndex={-1} id="product-directory">
            Product catalog
          </h2>
          {needsStore && !!directory.data?.length && (
            <SelectField
              label="Access store"
              value={store?.id ?? ''}
              onChange={(event) => selectStore(event.currentTarget.value)}
            >
              {!store && (
                <option value="" disabled>
                  Select a store
                </option>
              )}
              {directory.data.map((item) => (
                <option key={item.id} value={item.id}>
                  {item.name}
                </option>
              ))}
            </SelectField>
          )}
          <form
            className={styles.filters}
            key={JSON.stringify([term, status, sort])}
            onSubmit={(event) => {
              event.preventDefault();
              const values = new FormData(event.currentTarget);
              applyFilters(
                String(values.get('search')).trim(),
                String(values.get('status')),
                String(values.get('sort')),
              );
            }}
          >
            <TextInput
              label="Search products"
              name="search"
              type="search"
              maxLength={200}
              defaultValue={term}
              placeholder="Search name or SKU…"
              icon={<Search size={17} />}
            />
            <SelectField label="Status" name="status" defaultValue={status}>
              <option value="">All statuses</option>
              <option value="active">Active</option>
              <option value="inactive">Inactive</option>
            </SelectField>
            <SelectField label="Sort by" name="sort" defaultValue={sort}>
              {Object.entries(sortOptions).map(([value, label]) => (
                <option key={value} value={value}>
                  {label}
                </option>
              ))}
            </SelectField>
            <Button variant="primary" type="submit">
              Apply filters
            </Button>
          </form>
        </div>
        {showTable && (
          <div aria-busy={loading || catalog.isFetchingNextPage}>
            <DataTable caption="Product catalog">
              <thead>
                <tr>
                  <th scope="col">SKU</th>
                  <th scope="col">Name</th>
                  <th scope="col" data-align="end">
                    Unit price (USD)
                  </th>
                  <th scope="col">Status</th>
                  {canManage && <th scope="col">Actions</th>}
                </tr>
              </thead>
              <tbody>
                {loading
                  ? [1, 2, 3, 4, 5].map((row) => (
                      <tr key={row} aria-hidden="true">
                        {columns.map((column) => (
                          <td key={column}>
                            <span className={styles.skeleton} />
                          </td>
                        ))}
                      </tr>
                    ))
                  : rows.map((product) => (
                      <tr key={product.id}>
                        <td>{product.sku}</td>
                        <th scope="row">{product.name}</th>
                        <td data-align="end">
                          {usdAmount(
                            BigInt(product.unitPrice.replace('.', '')),
                          )}
                        </td>
                        <td>
                          <Badge
                            tone={product.isActive ? 'success' : 'neutral'}
                          >
                            {product.isActive ? 'Active' : 'Inactive'}
                          </Badge>
                        </td>
                        {canManage && (
                          <td>
                            <div className={actionStyles.rowActions}>
                              <ProductEditor
                                product={product}
                                onSaved={productSaved}
                                focusCatalog={focusCatalog}
                              />
                              {product.isActive && (
                                <ProductDeactivate
                                  product={product}
                                  onSaved={productSaved}
                                  focusCatalog={focusCatalog}
                                />
                              )}
                            </div>
                          </td>
                        )}
                      </tr>
                    ))}
              </tbody>
            </DataTable>
          </div>
        )}
        <div className={styles.footer}>
          <div role="status">
            {loading && 'Loading products…'}
            {showTable &&
              !loading &&
              `${rows.length} ${rows.length === 1 ? 'product' : 'products'} shown`}
            {!loading && !accessError && needsStore && !store && (
              <Notice tone="neutral">
                {directory.data?.length
                  ? 'Select an accessible store to view the catalog.'
                  : 'You need access to a store to view products.'}
              </Notice>
            )}
            {!loading &&
              !accessError &&
              (!live || canLoad) &&
              rows.length === 0 && (
                <Notice tone="neutral">
                  {term || status
                    ? 'No products match your filters.'
                    : 'No products are in the catalog yet.'}
                </Notice>
              )}
          </div>
          {accessError && (
            <ReadError
              error={accessError}
              deniedMessage="You don’t have permission to view this catalog."
              message={
                catalog.isFetchNextPageError
                  ? 'More products could not be loaded.'
                  : 'Products could not be loaded.'
              }
              onRetry={
                catalog.isFetchNextPageError
                  ? undefined
                  : needsStore && directory.isError
                    ? directory.refetch
                    : catalog.refetch
              }
              retryLabel="Retry"
            />
          )}
          {showTable && !loading && catalog.hasNextPage && (
            <Button
              disabled={catalog.isFetchingNextPage}
              onClick={() => {
                if (
                  catalog.error instanceof ApiError &&
                  catalog.error.code === 'invalid-cursor'
                ) {
                  void queryClient.resetQueries({ queryKey, exact: true });
                } else {
                  void catalog.fetchNextPage();
                }
              }}
            >
              {catalog.isFetchingNextPage
                ? 'Loading more…'
                : catalog.isFetchNextPageError &&
                    catalog.error instanceof ApiError &&
                    catalog.error.code === 'invalid-cursor'
                  ? 'Restart list'
                  : 'Load more products'}
            </Button>
          )}
        </div>
      </section>
    </>
  );
}
