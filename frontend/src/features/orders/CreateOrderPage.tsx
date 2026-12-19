import { FormError, ReadError } from '@/shared/ui/requestFeedback';
import { useQueryClient } from '@tanstack/react-query';
import { useEffect, useRef, useState } from 'react';
import { Link } from 'react-router';
import { useAccessibleStores } from '@/features/stores/useAccessibleStores';
import { InventoryProductPicker } from '@/features/inventory/InventoryProductPicker';
import type { InventoryProduct } from '@/features/inventory/InventoryProductPicker';
import type { Account, Order, Store } from '@/shared/api/client';
import { ApiError } from '@/shared/api/errors';
import { invalidateAffectedReads } from '@/shared/api/queryInvalidation';
import { sessionApi, useSession } from '@/shared/auth/session';
import { usdAmount } from '@/shared/format/usd';
import { Button, SelectField } from '@/shared/ui/controls';
import { Dialog } from '@/shared/ui/Dialog';
import { Notice } from '@/shared/ui/feedback';
import { PageHeading } from '@/shared/ui/PageHeading';
import pageStyles from '@/shared/ui/page.module.css';
import { canWriteOrders, hasOrderWrite } from './orderPermissions';
import {
  maxOrderLines,
  orderEstimate,
  orderFailureState,
  orderRequest,
  prepareOrder,
  readOrderIntent,
  readQuantity,
  rememberOrderIntent,
} from './orderIntent';
import type { OrderIntent, OrderLine } from './orderIntent';
import { OrderCart } from './OrderCart';
import { OrderStatusBadge } from './OrderStatusBadge';
import styles from './CreateOrderPage.module.css';

type OrderFormIssues = { message: string; lines?: Record<string, string> };
const utc = new Intl.DateTimeFormat('en-US', {
  dateStyle: 'medium',
  timeStyle: 'short',
  timeZone: 'UTC',
});

function submitError(error: unknown, attempt: OrderIntent): OrderFormIssues {
  if (attempt.state === 'pending')
    return {
      message:
        'RetailFlow could not confirm the order result. Retry this submission to check or complete the same order.',
    };
  if (attempt.state === 'conflict')
    return {
      message:
        'This submission key is bound to a different order. Check the earlier order before starting over.',
    };
  if (!(error instanceof ApiError))
    return { message: 'Could not create the order.' };
  if (error.code === 'insufficient-stock')
    return {
      message: `Stock conflict. ${error.message} Availability is being refreshed. Review the quantities before retrying.`,
    };
  const lines: Record<string, string> = {};
  const details: string[] = [];
  for (const [field, messages] of Object.entries(error.errors ?? {})) {
    const index = /^items\[(\d+)\]/i.exec(field)?.[1];
    const productId =
      index === undefined
        ? undefined
        : attempt.request.items[Number(index)]?.productId;
    if (productId) lines[productId] = messages.join(' ');
    else details.push(...messages);
  }
  return { message: details.join(' ') || error.message, lines };
}

function ProductChooser({
  storeId,
  disabled,
  onAdd,
}: {
  storeId: string;
  disabled: boolean;
  onAdd: (product: InventoryProduct) => void;
}) {
  const [open, setOpen] = useState(false);
  const content = useRef<HTMLDivElement>(null);
  return (
    <Dialog
      open={open}
      onOpenChange={setOpen}
      title="Add a product"
      description="Find an active product by name or SKU."
      trigger={<Button disabled={disabled}>Add product</Button>}
      onOpenAutoFocus={(event) => {
        const input = content.current?.querySelector('input');
        if (input) {
          event.preventDefault();
          input.focus();
        }
      }}
    >
      <div ref={content}>
        <InventoryProductPicker
          storeId={storeId}
          activeOnly
          confirmLabel="Add to order"
          onSelect={(product) => {
            setOpen(false);
            onAdd(product);
          }}
        />
      </div>
    </Dialog>
  );
}

function OrderForm({
  actorId,
  stores,
  initialStore,
}: {
  actorId: string;
  stores: Store[];
  initialStore: string;
}) {
  const client = useQueryClient();
  const [intent, setIntent] = useState(() => readOrderIntent(actorId));
  const [storeId, setStoreId] = useState(
    () => intent?.request.storeId ?? initialStore,
  );
  const [lines, setLines] = useState<OrderLine[]>(() => intent?.lines ?? []);
  const [error, setError] = useState<OrderFormIssues>();
  const [message, setMessage] = useState<string>();
  const [saving, setSaving] = useState(false);
  const [receipt, setReceipt] = useState<Order>();
  const inFlight = useRef(false);
  const errorSummary = useRef<HTMLDivElement>(null);
  const receiptHeading = useRef<HTMLHeadingElement>(null);
  const storeField = useRef<HTMLSelectElement>(null);
  const itemsHeading = useRef<HTMLHeadingElement>(null);
  const recover = intent?.state === 'pending';
  const conflicted = intent?.state === 'conflict';
  const locked = saving || recover || conflicted;
  const store = stores.find((item) => item.id === storeId);
  const estimate = orderEstimate(lines);

  useEffect(() => {
    if (error && !saving) errorSummary.current?.focus();
  }, [error, saving]);
  useEffect(() => {
    if (receipt) receiptHeading.current?.focus();
  }, [receipt]);

  function remember(next: OrderIntent | null) {
    rememberOrderIntent(actorId, next);
    setIntent(next);
  }

  function startOver() {
    remember(null);
    setReceipt(undefined);
    setLines([]);
    setError(undefined);
    setMessage(undefined);
    requestAnimationFrame(() => storeField.current?.focus());
  }

  function edit(id: string, quantity?: string) {
    if (locked) return;
    const removed =
      quantity === undefined ? lines.find((line) => line.id === id) : undefined;
    setLines((current) =>
      quantity === undefined
        ? current.filter((line) => line.id !== id)
        : current.map((line) =>
            line.id === id ? { ...line, quantity } : line,
          ),
    );
    if (removed) {
      setMessage(`${removed.sku} removed.`);
      requestAnimationFrame(() => itemsHeading.current?.focus());
    } else {
      setMessage(undefined);
    }
    setError(undefined);
  }

  function add(product: InventoryProduct) {
    if (locked || lines.length >= maxOrderLines) return;
    if (lines.some((line) => line.id === product.id)) {
      setMessage(
        `${product.sku} is already in the order. Update its quantity in the cart.`,
      );
      return;
    }
    setLines((current) => [...current, { ...product, quantity: '1' }]);
    setMessage(`${product.sku} added.`);
    setError(undefined);
  }

  async function submit() {
    if (inFlight.current || !store || conflicted) return;
    const request = recover ? intent.request : orderRequest(store.id, lines);
    if (!request) {
      const errors = Object.fromEntries(
        lines
          .filter((line) => readQuantity(line.quantity) === undefined)
          .map((line) => [
            line.id,
            'Enter a whole number from 1 to 2,147,483,647.',
          ]),
      );
      setError({
        message: 'Check the order items and quantities.',
        lines: errors,
      });
      return;
    }
    const attempt = prepareOrder(
      request,
      recover ? intent.lines : lines,
      intent,
    );
    inFlight.current = true;
    remember(attempt);
    setSaving(true);
    setError(undefined);
    setMessage(undefined);
    try {
      const { data } = await sessionApi.createOrder(
        attempt.request,
        attempt.key,
      );
      setReceipt(data);
      // An idempotent replay can return a terminal order, including a confirmed sale.
      void invalidateAffectedReads(client, 'order', data.id);
    } catch (failure) {
      const state = orderFailureState(failure, recover);
      const updated = { ...attempt, state };
      remember(updated);
      setError(submitError(failure, updated));
      if (
        failure instanceof ApiError &&
        failure.code === 'insufficient-stock'
      ) {
        void client.invalidateQueries({
          queryKey: ['inventory', 'order-stock', request.storeId],
        });
      }
    } finally {
      inFlight.current = false;
      setSaving(false);
    }
  }

  if (receipt) {
    return (
      <section
        className={`${pageStyles.panel} ${pageStyles.panelHeader} ${styles.receipt}`}
        aria-labelledby="order-receipt"
      >
        <h2 id="order-receipt" tabIndex={-1} ref={receiptHeading}>
          Order recorded
        </h2>
        <p>
          Order ID <code>{receipt.id}</code>
        </p>
        <p>
          Status: <OrderStatusBadge status={receipt.status} />
        </p>
        {receipt.status === 'reserved' && (
          <p>
            Reservation expires{' '}
            <time dateTime={receipt.expiresAt}>
              {utc.format(new Date(receipt.expiresAt))} UTC
            </time>
            .
          </p>
        )}
        <p>
          Total from the order:{' '}
          <strong>
            {usdAmount(BigInt(receipt.totalAmount.replace('.', '')))}
          </strong>
        </p>
        <div className={styles.actions}>
          <Link
            className={pageStyles.link}
            to={`/app/orders/${receipt.id}?${new URLSearchParams({ store: receipt.storeId })}`}
            onClick={() => remember(null)}
          >
            View order details
          </Link>
          <Button variant="primary" onClick={startOver}>
            Create another order
          </Button>
          <Link
            className={pageStyles.link}
            to="/app/orders"
            onClick={() => remember(null)}
          >
            Back to Orders
          </Link>
        </div>
      </section>
    );
  }

  return (
    <div className={styles.form}>
      <SelectField
        ref={storeField}
        label="Order store"
        required
        disabled={locked}
        value={storeId}
        onChange={(event) => {
          setStoreId(event.currentTarget.value);
          setError(undefined);
          setMessage(undefined);
        }}
      >
        <option value="">Select a store</option>
        {storeId && !store && (
          <option value={storeId}>
            Previously selected store (unavailable)
          </option>
        )}
        {stores.map((item) => (
          <option key={item.id} value={item.id}>
            {item.name}
          </option>
        ))}
      </SelectField>
      {recover && !error && !saving && (
        <Notice tone="warning">
          An order submission is saved in this tab. Retry it to check or
          complete the same order.
        </Notice>
      )}
      {conflicted && !error && (
        <Notice tone="warning">
          This submission key is bound to a different order.
        </Notice>
      )}
      {locked && !store && (
        <Notice tone="warning">
          You currently lack order access to the store for this submission.
        </Notice>
      )}
      {error && <FormError ref={errorSummary}>{error.message}</FormError>}
      <p role="status" aria-atomic="true" className={styles.details}>
        {message}
      </p>
      <section className={pageStyles.panel} aria-labelledby="order-items">
        <div className={styles.header}>
          <div>
            <h2 id="order-items" ref={itemsHeading} tabIndex={-1}>
              Order items
            </h2>
            <p className={styles.details}>
              Prices and stock are estimates. RetailFlow checks current stock
              and records prices when it reserves the order.
            </p>
          </div>
          {store && !locked && (
            <ProductChooser
              key={store.id}
              storeId={store.id}
              disabled={lines.length >= maxOrderLines}
              onAdd={add}
            />
          )}
        </div>

        <form
          className={styles.cart}
          noValidate
          aria-busy={saving}
          onSubmit={(event) => {
            event.preventDefault();
            void submit();
          }}
        >
          {lines.length ? (
            <OrderCart
              lines={lines}
              storeId={store?.id ?? ''}
              locked={locked}
              errors={error?.lines ?? {}}
              onQuantity={edit}
              onRemove={edit}
            />
          ) : (
            <div className={pageStyles.panelHeader}>
              <Notice tone="neutral">
                {store
                  ? 'Add a product to start the order.'
                  : 'Select a store to find products and check stock.'}
              </Notice>
            </div>
          )}
          <div className={styles.footer}>
            <span>
              Estimated total{' '}
              <strong>
                {estimate === undefined ? '—' : usdAmount(estimate)}
              </strong>
            </span>
            {conflicted ? (
              <Button onClick={startOver}>Discard conflicted draft</Button>
            ) : (
              <Button
                variant="primary"
                type="submit"
                disabled={saving || !store || !lines.length}
              >
                {saving
                  ? 'Submitting…'
                  : recover
                    ? 'Retry same submission'
                    : 'Reserve order'}
              </Button>
            )}
          </div>
        </form>
      </section>
    </div>
  );
}

function LiveCreateOrder({ account }: { account: Account }) {
  const allowed = hasOrderWrite(account);
  const { directory, selectedId } = useAccessibleStores(allowed);
  const stores =
    directory.data?.filter((store) => canWriteOrders(account, store)) ?? [];
  const initialStore = stores.some((store) => store.id === selectedId)
    ? selectedId
    : '';

  if (!allowed)
    return (
      <Notice tone="warning">
        Your account does not have permission to create orders.
      </Notice>
    );
  if (directory.isPending) return <p role="status">Loading stores…</p>;
  if (directory.isError)
    return (
      <div className={styles.form}>
        <ReadError
          error={directory.error}
          message="Could not load stores for order creation."
          deniedMessage="You don’t have permission to load stores for order creation."
          onRetry={directory.refetch}
        />
      </div>
    );
  if (!stores.length)
    return (
      <Notice tone="warning">
        No active stores are available for order creation.
      </Notice>
    );
  return (
    <OrderForm
      key={account.id}
      actorId={account.id}
      stores={stores}
      initialStore={initialStore}
    />
  );
}

export function CreateOrderPage() {
  const session = useSession();
  return (
    <>
      <PageHeading
        title="Create order"
        description="Build a cart and reserve stock at one store."
      >
        <Link to="/app/orders" className={pageStyles.link}>
          Back to Orders
        </Link>
      </PageHeading>
      {session.kind === 'authenticated' ? (
        <LiveCreateOrder account={session.account} />
      ) : (
        <Notice tone="neutral">Sign in to create a real order.</Notice>
      )}
    </>
  );
}
