import { useInfiniteQuery, useQueryClient } from '@tanstack/react-query';
import { ChevronRight, Search } from 'lucide-react';
import { useRef } from 'react';
import { Link, useNavigate, useSearchParams } from 'react-router';
import { ApiError } from '@/shared/api/client';
import { sessionApi, useSession } from '@/shared/auth/session';
import { Button, SelectField, TextInput } from '@/shared/ui/controls';
import { DataTable } from '@/shared/ui/DataTable';
import { Badge, Notice } from '@/shared/ui/feedback';
import { PageHeading } from '@/shared/ui/PageHeading';
import styles from '@/shared/ui/page.module.css';
import { scopedPath, stores, useStoreScope } from './storeScope';
import { StoreEditor } from './StoreActions';
import { StoreReadError } from './StoreReadError';
import { directoryKey } from './storeQueries';
import directoryStyles from './stores.module.css';

function SampleStoresPage() {
  const { scope } = useStoreScope();
  return (
    <>
      <PageHeading
        title="Stores"
        description="Browse your store directory and open inventory for a location."
      />
      <section className={styles.panel} aria-labelledby="store-directory">
        <div className={styles.panelHeader}>
          <h2 id="store-directory">Store directory</h2>
        </div>
        <DataTable caption="Store directory">
          <thead>
            <tr>
              <th scope="col">Store</th>
              <th scope="col">Code</th>
              <th scope="col">Location</th>
              <th scope="col">Inventory</th>
            </tr>
          </thead>
          <tbody>
            {stores.map((store) => (
              <tr key={store.id}>
                <th scope="row">
                  {store.name}{' '}
                  {scope === store.id && (
                    <Badge tone="info">Current store</Badge>
                  )}
                </th>
                <td>{store.code}</td>
                <td>{store.city}</td>
                <td>
                  <Link
                    className={styles.link}
                    to={scopedPath('/sample/inventory', store.id)}
                    aria-label={`View inventory for ${store.name}`}
                  >
                    View inventory
                  </Link>
                </td>
              </tr>
            ))}
          </tbody>
        </DataTable>
      </section>
    </>
  );
}

function LiveStoresPage({ canManage }: { canManage: boolean }) {
  const [params, setParams] = useSearchParams();
  const navigate = useNavigate();
  const client = useQueryClient();
  const results = useRef<HTMLHeadingElement>(null);
  const term = params.get('search')?.trim() || '';
  const status =
    params.get('status') === 'inactive'
      ? 'inactive'
      : params.get('status') === 'active'
        ? 'active'
        : '';
  const key = [...directoryKey, term, status];
  const directory = useInfiniteQuery({
    queryKey: key,
    queryFn: ({ pageParam, signal }) =>
      sessionApi
        .listStores(
          {
            search: term || undefined,
            isActive: status ? status === 'active' : undefined,
            limit: 25,
            sort: 'code',
            cursor: pageParam ?? undefined,
          },
          { signal },
        )
        .then(({ data }) => data),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.nextCursor,
  });
  const query = params.toString();
  const suffix = query ? `?${query}` : '';
  const rows = [
    ...new Map(
      directory.data?.pages
        .flatMap((page) => page.items)
        .map((store) => [store.id, store]),
    ).values(),
  ];
  const denied =
    directory.error instanceof ApiError && directory.error.status === 403;
  const expiredCursor =
    directory.error instanceof ApiError &&
    directory.error.code === 'invalid-cursor';

  function applyFilters(search: string, nextStatus: string) {
    const next = new URLSearchParams();
    if (search) next.set('search', search);
    if (nextStatus) next.set('status', nextStatus);
    results.current?.focus({ preventScroll: true });
    setParams(next, { preventScrollReset: true });
  }

  return (
    <>
      <PageHeading
        title="Stores"
        description="Browse your store directory and view each location’s status."
      >
        {canManage && !denied && (
          <StoreEditor
            onSaved={(store) => {
              void navigate(`/app/stores/${store.id}${suffix}`);
            }}
          />
        )}
      </PageHeading>
      <section className={styles.panel} aria-labelledby="store-directory">
        <div
          className={`${styles.panelHeader} ${directoryStyles.directoryHeader}`}
        >
          <h2 id="store-directory" ref={results} tabIndex={-1}>
            Store directory
          </h2>
          <form
            className={directoryStyles.filters}
            key={`${term}:${status}`}
            onSubmit={(event) => {
              event.preventDefault();
              const values = new FormData(event.currentTarget);
              applyFilters(
                String(values.get('search') ?? '').trim(),
                String(values.get('status') ?? ''),
              );
            }}
          >
            <TextInput
              label="Search stores"
              hideLabel
              name="search"
              type="search"
              maxLength={200}
              placeholder="Search name, code, or city…"
              icon={<Search size={16} />}
              defaultValue={term}
            />
            <SelectField
              label="Store status"
              hideLabel
              name="status"
              defaultValue={status}
            >
              <option value="">All statuses</option>
              <option value="active">Active</option>
              <option value="inactive">Inactive</option>
            </SelectField>
            <Button type="submit">Apply filters</Button>
            {(term || status) && (
              <Button variant="ghost" onClick={() => applyFilters('', '')}>
                Clear filters
              </Button>
            )}
          </form>
        </div>
        {directory.isPending ? (
          <p className={directoryStyles.state} role="status">
            Loading stores…
          </p>
        ) : directory.isError && (denied || !directory.isFetchNextPageError) ? (
          <StoreReadError
            error={directory.error}
            retry={() => {
              if (expiredCursor)
                return client.resetQueries({ queryKey: key, exact: true });
              return directory.refetch();
            }}
          />
        ) : rows.length === 0 ? (
          <div className={directoryStyles.state}>
            <Notice tone="neutral">
              {term || status
                ? 'No stores match your filters.'
                : 'No stores are available for this account.'}
            </Notice>
          </div>
        ) : (
          <>
            <DataTable caption="Store directory">
              <thead>
                <tr>
                  <th scope="col">Store</th>
                  <th scope="col">Code</th>
                  <th scope="col">Location</th>
                  <th scope="col">Status</th>
                  <th scope="col">
                    <span className="sr-only">Actions</span>
                  </th>
                </tr>
              </thead>
              <tbody>
                {rows.map((store) => (
                  <tr key={store.id}>
                    <th scope="row">
                      <Link
                        className={styles.link}
                        to={`/app/stores/${store.id}${suffix}`}
                      >
                        {store.name}
                      </Link>
                    </th>
                    <td>{store.code}</td>
                    <td>
                      {[store.city, store.region, store.countryCode]
                        .filter(Boolean)
                        .join(', ')}
                    </td>
                    <td>
                      <Badge tone={store.isActive ? 'success' : 'neutral'}>
                        {store.isActive ? 'Active' : 'Inactive'}
                      </Badge>
                    </td>
                    <td data-align="end">
                      <Link
                        className={directoryStyles.detailsLink}
                        to={`/app/stores/${store.id}${suffix}`}
                        aria-label={`View details for ${store.name}`}
                      >
                        Details <ChevronRight size={16} aria-hidden="true" />
                      </Link>
                    </td>
                  </tr>
                ))}
              </tbody>
            </DataTable>
            {directory.isFetchNextPageError && (
              <div className={directoryStyles.state} role="alert">
                <Notice tone="warning">
                  {expiredCursor
                    ? 'This page link expired. Reload the first page to continue.'
                    : 'Couldn’t load the next page.'}
                </Notice>
              </div>
            )}
            <footer className={directoryStyles.pagination}>
              <p role="status">
                Showing {rows.length} {rows.length === 1 ? 'store' : 'stores'}
              </p>
              {expiredCursor ? (
                <Button
                  onClick={() =>
                    void client.resetQueries({ queryKey: key, exact: true })
                  }
                >
                  Reload first page
                </Button>
              ) : (
                directory.hasNextPage && (
                  <Button
                    onClick={() => void directory.fetchNextPage()}
                    disabled={directory.isFetching}
                  >
                    {directory.isFetchingNextPage
                      ? 'Loading more…'
                      : directory.isFetchNextPageError
                        ? 'Retry next page'
                        : 'Load more stores'}
                  </Button>
                )
              )}
            </footer>
          </>
        )}
      </section>
    </>
  );
}

export function StoresPage() {
  const session = useSession();
  return session.kind === 'authenticated' ? (
    <LiveStoresPage canManage={session.account.isAdmin} />
  ) : (
    <SampleStoresPage />
  );
}
