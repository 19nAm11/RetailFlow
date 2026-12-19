import { RetryButton } from '@/shared/ui/requestFeedback';
import { useQuery } from '@tanstack/react-query';
import { useRef, useState } from 'react';
import { Link, useSearchParams } from 'react-router';
import { scopedPath } from '@/features/stores/storeScope';
import { useAccessibleStores } from '@/features/stores/useAccessibleStores';
import type { Account } from '@/shared/api/client';
import { isResourceId } from '@/shared/api/resourceId';
import { sessionApi, useSession } from '@/shared/auth/session';
import { Button, SelectField, TextInput } from '@/shared/ui/controls';
import { Dialog } from '@/shared/ui/Dialog';
import { Notice } from '@/shared/ui/feedback';
import { PageHeading } from '@/shared/ui/PageHeading';
import pageStyles from '@/shared/ui/page.module.css';
import {
  canAuditInventory,
  hasInventoryAuditAccess,
} from './inventoryAuditAccess';
import { InventoryProductPicker } from './InventoryProductPicker';
import {
  movementDates,
  movementKind,
  movementLabels,
} from './movementHistoryFilters';
import { MovementResults } from './MovementResults';
import styles from './MovementHistoryPage.module.css';

function ProductFilter({
  storeId,
  productId,
  onChange,
}: {
  storeId: string;
  productId: string;
  onChange: (id: string) => void;
}) {
  const [open, setOpen] = useState(false);
  const content = useRef<HTMLDivElement>(null);
  const validId = isResourceId(productId);
  const product = useQuery({
    queryKey: ['movement-product-filter', storeId, productId],
    queryFn: ({ signal }) =>
      sessionApi
        .getProduct(storeId, productId, { signal })
        .then(({ data }) => data),
    enabled: validId,
  });

  return (
    <div className={styles.product} role="group" aria-label="Product filter">
      <p>
        {!product.isError && product.data
          ? `Product: ${product.data.sku} · ${product.data.name}`
          : validId
            ? product.isPending
              ? 'Loading selected product…'
              : `Product ID: ${productId}`
            : 'All products'}
      </p>
      <div className={styles.productButtons}>
        <Dialog
          open={open}
          onOpenChange={setOpen}
          title="Filter by product"
          description="Search the catalog by name or SKU."
          trigger={
            <Button>{productId ? 'Change product' : 'Choose product'}</Button>
          }
          onOpenAutoFocus={(event) => {
            const search = content.current?.querySelector('input');
            if (search) {
              event.preventDefault();
              search.focus();
            }
          }}
        >
          <div ref={content}>
            <InventoryProductPicker
              storeId={storeId}
              confirmLabel="Apply product filter"
              onSelect={(item) => {
                setOpen(false);
                onChange(item.id);
              }}
            />
          </div>
        </Dialog>
        {productId && (
          <Button onClick={() => onChange('')}>Clear product</Button>
        )}
      </div>
    </div>
  );
}

function DateAndTypeFilters({
  from,
  through,
  kind,
  onApply,
}: {
  from: string;
  through: string;
  kind: string;
  onApply: (filters: Record<'from' | 'through' | 'kind', string>) => void;
}) {
  const form = useRef<HTMLFormElement>(null);
  const [issues, setIssues] = useState<{ from?: string; through?: string }>();
  return (
    <form
      className={styles.filters}
      ref={form}
      noValidate
      onSubmit={(event) => {
        event.preventDefault();
        const values = new FormData(event.currentTarget);
        const filters = {
          from: String(values.get('from') ?? ''),
          through: String(values.get('through') ?? ''),
          kind: String(values.get('kind') ?? ''),
        };
        const dates = movementDates(filters.from, filters.through);
        if ('errors' in dates) {
          setIssues(dates.errors);
          const field = dates.errors.from ? 'from' : 'through';
          form.current
            ?.querySelector<HTMLInputElement>(`[name="${field}"]`)
            ?.focus();
          return;
        }
        setIssues(undefined);
        onApply(filters);
      }}
    >
      <TextInput
        label="From date (UTC)"
        name="from"
        type="date"
        defaultValue={from}
        error={issues?.from}
      />
      <TextInput
        label="Through date (UTC)"
        name="through"
        type="date"
        defaultValue={through}
        error={issues?.through}
      />
      <SelectField
        label="Movement type"
        name="kind"
        defaultValue={movementKind(kind) ?? ''}
      >
        <option value="">All movement types</option>
        {Object.entries(movementLabels).map(([value, label]) => (
          <option key={value} value={value}>
            {label}
          </option>
        ))}
      </SelectField>
      <Button variant="primary" type="submit">
        Apply filters
      </Button>
    </form>
  );
}

function LiveHistory({ account }: { account: Account }) {
  const allowed = hasInventoryAuditAccess(account);
  const { directory, selectedId } = useAccessibleStores(allowed);
  const [params, setParams] = useSearchParams();
  const heading = useRef<HTMLHeadingElement>(null);
  const stores =
    directory.data?.filter((store) => canAuditInventory(account, store)) ?? [];
  const store = !directory.isError
    ? stores.find((item) => item.id === selectedId)
    : undefined;
  const from = params.get('from') ?? '';
  const through = params.get('through') ?? '';
  const kind = params.get('kind') ?? '';
  const product = params.get('product')?.toLowerCase() ?? '';
  const dates = movementDates(from, through);
  const filterError =
    'errors' in dates
      ? (dates.errors.from ?? dates.errors.through)
      : product && !isResourceId(product)
        ? 'Choose a valid product filter.'
        : kind && !movementKind(kind)
          ? 'Choose a valid movement type.'
          : undefined;

  function apply(values: Record<string, string>) {
    const next = new URLSearchParams(params);
    for (const [key, value] of Object.entries(values)) {
      if (value) next.set(key, value);
      else next.delete(key);
    }
    if (!('store' in values)) heading.current?.focus({ preventScroll: true });
    setParams(next, { preventScrollReset: true });
  }

  return (
    <>
      <PageHeading
        title="Inventory Movement History"
        description="Review stock and reservation changes recorded for a store."
      >
        <Link
          className={pageStyles.link}
          to={scopedPath('/app/inventory', store?.id ?? 'all')}
        >
          Back to Inventory
        </Link>
      </PageHeading>
      <section
        className={pageStyles.panel}
        aria-labelledby="movement-history-results"
      >
        <div className={`${pageStyles.panelHeader} ${styles.header}`}>
          <h2 id="movement-history-results" ref={heading} tabIndex={-1}>
            Movement records
          </h2>
          {stores.length > 0 && (
            <div className={styles.filters}>
              <SelectField
                label="Store"
                value={store?.id ?? ''}
                disabled={directory.isError}
                onChange={(event) =>
                  apply({ store: event.currentTarget.value })
                }
              >
                <option value="">Select a store</option>
                {stores.map((item) => (
                  <option key={item.id} value={item.id}>
                    {item.name}
                    {item.isActive ? '' : ' (inactive)'}
                  </option>
                ))}
              </SelectField>
              {store && (
                <ProductFilter
                  key={store.id}
                  storeId={store.id}
                  productId={product}
                  onChange={(value) => apply({ product: value })}
                />
              )}
            </div>
          )}
          {store && (
            <>
              <DateAndTypeFilters
                key={JSON.stringify([from, through, kind])}
                from={from}
                through={through}
                kind={kind}
                onApply={apply}
              />
              <p className={styles.hint}>
                Dates include the full selected UTC days. Newest movements
                appear first.
              </p>
              {(product || from || through || kind) && (
                <div>
                  <Button
                    onClick={() =>
                      apply({ product: '', from: '', through: '', kind: '' })
                    }
                  >
                    Clear all filters
                  </Button>
                </div>
              )}
              {filterError && (
                <div role="alert">
                  <Notice tone="warning">{filterError}</Notice>
                </div>
              )}
            </>
          )}
        </div>
        {!allowed ? (
          <div role="status" className={styles.state}>
            <Notice tone="warning">
              Your account does not have inventory audit access.
            </Notice>
          </div>
        ) : directory.isPending ? (
          <p role="status" className={styles.state}>
            Loading stores…
          </p>
        ) : directory.isError ? (
          <div className={styles.state}>
            <div role="alert">
              <Notice tone="danger">
                Could not load stores for movement history.
              </Notice>
            </div>
            <div>
              <RetryButton onRetry={directory.refetch}>Try again</RetryButton>
            </div>
          </div>
        ) : !store ? (
          <div role="status" className={styles.state}>
            <Notice tone="neutral">
              {!stores.length
                ? 'No stores are available for inventory audit.'
                : selectedId === 'all'
                  ? 'Select a store to view its movement history.'
                  : 'Movement history is unavailable for this store. Select a store you can audit.'}
            </Notice>
          </div>
        ) : (
          !filterError &&
          !('errors' in dates) && (
            <MovementResults
              key={JSON.stringify([store.id, product, from, through, kind])}
              actorId={account.id}
              filters={{
                storeId: store.id,
                productId: product || undefined,
                kind: movementKind(kind),
                ...dates,
              }}
            />
          )
        )}
      </section>
    </>
  );
}

export function MovementHistoryPage() {
  const session = useSession();
  return session.kind === 'authenticated' ? (
    <LiveHistory account={session.account} />
  ) : (
    <PageHeading
      title="Inventory Movement History"
      description="Sign in to view real inventory movement records."
    />
  );
}
