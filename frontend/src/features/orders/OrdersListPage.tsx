import { RetryButton } from '@/shared/ui/requestFeedback';
import { useRef, useState } from 'react';
import { Link, useSearchParams } from 'react-router';
import { scopedPath } from '@/features/stores/storeScope';
import { useAccessibleStores } from '@/features/stores/useAccessibleStores';
import type { Account } from '@/shared/api/client';
import { ApiError } from '@/shared/api/errors';
import { utcDateRange } from '@/shared/format/utcDateRange';
import { Button, SelectField, TextInput } from '@/shared/ui/controls';
import { Notice } from '@/shared/ui/feedback';
import { PageHeading } from '@/shared/ui/PageHeading';
import pageStyles from '@/shared/ui/page.module.css';
import { canWriteOrders } from './orderPermissions';
import { OrderResults } from './OrderResults';
import { orderStatusLabels } from './OrderStatusBadge';
import styles from './OrdersList.module.css';

type OrderFilters = { status: string; from: string; through: string };

function knownStatus(status: string) {
  return Object.hasOwn(orderStatusLabels, status)
    ? (status as keyof typeof orderStatusLabels)
    : undefined;
}

function Filters({
  current,
  apply,
}: {
  current: OrderFilters;
  apply: (values: OrderFilters) => void;
}) {
  const [errors, setErrors] = useState<{ from?: string; through?: string }>();
  return (
    <form
      className={styles.filters}
      noValidate
      onSubmit={(event) => {
        event.preventDefault();
        const fields = new FormData(event.currentTarget);
        const filters = {
          status: String(fields.get('status') ?? ''),
          from: String(fields.get('from') ?? ''),
          through: String(fields.get('through') ?? ''),
        };
        const dates = utcDateRange(filters.from, filters.through);
        if ('errors' in dates) {
          setErrors(dates.errors);
          const field = dates.errors.from ? 'from' : 'through';
          event.currentTarget
            .querySelector<HTMLInputElement>(`[name="${field}"]`)
            ?.focus();
          return;
        }
        setErrors(undefined);
        apply(filters);
      }}
    >
      <SelectField
        label="Order status"
        name="status"
        defaultValue={knownStatus(current.status) ?? ''}
      >
        <option value="">All statuses</option>
        {Object.entries(orderStatusLabels).map(([value, label]) => (
          <option value={value} key={value}>
            {label}
          </option>
        ))}
      </SelectField>
      <TextInput
        label="Created from (UTC)"
        type="date"
        name="from"
        defaultValue={current.from}
        error={errors?.from}
      />
      <TextInput
        label="Created through (UTC)"
        type="date"
        name="through"
        defaultValue={current.through}
        error={errors?.through}
      />
      <Button variant="primary" type="submit">
        Apply filters
      </Button>
    </form>
  );
}

export function OrdersListPage({ account }: { account: Account }) {
  const { directory, selectedId, selectedStore } = useAccessibleStores(true);
  const [params, setParams] = useSearchParams();
  const heading = useRef<HTMLHeadingElement>(null);
  const status = params.get('status') ?? '';
  const from = params.get('from') ?? '';
  const through = params.get('through') ?? '';
  const dates = utcDateRange(from, through);
  const filterError =
    'errors' in dates
      ? (dates.errors.from ?? dates.errors.through)
      : status && !knownStatus(status)
        ? 'Choose a valid order status.'
        : undefined;
  const directoryDenied =
    directory.error instanceof ApiError && directory.error.status === 403;
  const storeId = selectedStore?.id;
  const unavailable = selectedId !== 'all' && !selectedStore;
  const writableStores =
    directory.isSuccess &&
    directory.data.some((store) => canWriteOrders(account, store));
  const initialStore =
    selectedStore && canWriteOrders(account, selectedStore)
      ? selectedStore.id
      : 'all';
  const search = params.size ? `?${params.toString()}` : '';

  function apply(values: OrderFilters) {
    const next = new URLSearchParams(params);
    for (const [key, value] of Object.entries(values)) {
      if (value) next.set(key, value);
      else next.delete(key);
    }
    heading.current?.focus({ preventScroll: true });
    setParams(next, { preventScrollReset: true });
  }

  return (
    <>
      <PageHeading
        title="Orders"
        description={
          selectedStore
            ? `Review orders for ${selectedStore.name}.`
            : 'Review orders across stores you can access.'
        }
      >
        {writableStores && (
          <Link
            className={pageStyles.link}
            to={scopedPath('/app/orders/new', initialStore)}
          >
            Create order
          </Link>
        )}
      </PageHeading>
      <section className={pageStyles.panel} aria-labelledby="orders-results">
        <div className={`${pageStyles.panelHeader} ${styles.header}`}>
          <h2 id="orders-results" ref={heading} tabIndex={-1}>
            Order history
          </h2>
          <Filters
            key={JSON.stringify([status, from, through])}
            current={{ status, from, through }}
            apply={apply}
          />
          <p className={styles.hint}>
            Date filters include the full selected UTC days. Newest orders
            appear first.
          </p>
          {(status || from || through) && (
            <div>
              <Button
                onClick={() => apply({ status: '', from: '', through: '' })}
              >
                Clear filters
              </Button>
            </div>
          )}
          {filterError && (
            <div role="alert">
              <Notice tone="warning">{filterError}</Notice>
            </div>
          )}
        </div>
        {directory.isPending ? (
          <p role="status" className={styles.state}>
            Loading stores…
          </p>
        ) : directory.isError ? (
          <div className={styles.state}>
            <div role="alert">
              <Notice tone={directoryDenied ? 'warning' : 'danger'}>
                {directoryDenied
                  ? 'You don’t have permission to view store orders.'
                  : 'Could not load stores for order history.'}
              </Notice>
            </div>
            {!directoryDenied && (
              <div>
                <RetryButton onRetry={directory.refetch}>Try again</RetryButton>
              </div>
            )}
          </div>
        ) : unavailable ? (
          <div className={styles.state} role="alert">
            <Notice tone="warning">
              This store is unavailable. Use the current store selector to
              choose a store you can access.
            </Notice>
          </div>
        ) : !directory.data?.length ? (
          <div className={styles.state} role="status">
            <Notice tone="neutral">
              No stores are available for this account.
            </Notice>
          </div>
        ) : (
          !filterError &&
          !('errors' in dates) && (
            <OrderResults
              key={JSON.stringify([
                storeId,
                status,
                from,
                through,
                directory.data.map((store) => store.id).sort(),
              ])}
              stores={directory.data}
              search={search}
              filters={{
                storeId,
                status: knownStatus(status),
                createdFrom: dates.fromInclusive,
                createdBefore: dates.beforeExclusive,
              }}
            />
          )
        )}
      </section>
    </>
  );
}
